using LeadStoreAutoBot.Models;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Регулятор нагрузки на API: ограничитель параллельности, общий ритм запросов
/// и предохранитель (circuit breaker) на случай, когда сервис лёг.
///
/// Логика простая и намеренно консервативная:
///  • одновременно в полёте не больше <see cref="ResilienceOptions.MaxParallel"/> запросов;
///  • между стартами запросов выдерживается общий интервал, который САМ РАСТЁТ при сбоях
///    и опадает при успехах (адаптивный ритм — вместо того чтобы долбить лежащий сервер);
///  • если подряд прилетело N сетевых отказов — предохранитель размыкается, ВСЕ потоки
///    встают, и отдельная задача-«лекарь» пингует сервис с растущей паузой, пока тот не оживёт.
///
/// Важно: вставший на предохранителе прогон ничего не теряет — задания остаются в очереди
/// и продолжатся с того же места, как только сервис ответит.
/// </summary>
public sealed class ApiThrottle : IDisposable
{
    private readonly ResilienceOptions _o;
    private readonly Action<string, LogLevel> _log;
    private readonly Func<CancellationToken, Task<bool>> _probe;
    private readonly Action<string>? _status;

    private readonly SemaphoreSlim _slots;
    private readonly SemaphoreSlim _pace = new(1, 1);
    private readonly object _sync = new();

    private TaskCompletionSource<bool>? _breaker;   // не null → предохранитель разомкнут
    private readonly CancellationTokenSource _lifetime = new();
    private long _retryAfterTicks;
    private long _lastStartTicks;
    private int _consecutiveFailures;
    private int _extraDelayMs;
    private int _limit, _active, _fast;
    private TaskCompletionSource<bool>? _capacity;
    internal int CurrentLimit { get { lock (_sync) return _limit; } }

    private void SignalCapacity()
    {
        _capacity?.TrySetResult(true);
        _capacity = null;
    }

    private void SlowDown()
    {
        _fast = 0;
        _limit = Math.Max(1, _limit / 2);
    }

    /// <summary>Сервис не поднялся за отведённое время — новые задания брать нельзя.</summary>
    public bool GaveUp { get; private set; }

    /// <summary>Сколько раз за прогон срабатывал предохранитель (идёт в отчёт).</summary>
    public int BreakerTrips { get; private set; }

    /// <summary>Сколько всего секунд простояли в ожидании сервиса.</summary>
    public int StalledSeconds { get; private set; }

    public bool IsOpen { get { lock (_sync) return _breaker != null; } }

    public ApiThrottle(ResilienceOptions options,
                       Func<CancellationToken, Task<bool>> healthProbe,
                       Action<string, LogLevel> log,
                       Action<string>? status = null)
    {
        _o = options;
        _limit = Math.Min(8, options.MaxParallel);
        _probe = healthProbe;
        _log = log;
        _status = status;
        _slots = new SemaphoreSlim(options.MaxParallel, options.MaxParallel);
    }

    /// <summary>
    /// Дождаться права отправить запрос. Возвращает false если сервис так и не ожил
    /// (тогда воркер должен закончить работу, не трогая оставшиеся задания).
    /// При true обязательно вызвать <see cref="Release"/> в finally.
    /// </summary>
    public async Task<bool> WaitTurnAsync(CancellationToken ct)
    {
        while (true)
        {
            Task? wait;
            lock (_sync)
            {
                if (GaveUp) return false;
                wait = _breaker?.Task;
                if (wait == null && _active >= _limit)
                    wait = (_capacity ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            if (wait != null)
            {
                await wait.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }

            await _slots.WaitAsync(ct).ConfigureAwait(false);
            bool granted = false;
            try
            {
                await _pace.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Пока поток ждал своей очереди, другой мог получить 429 или открыть предохранитель.
                    while (true)
                    {
                        long delay;
                        lock (_sync)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (GaveUp) return false;
                            if (_breaker != null || _active >= _limit) break;
                            long now = Environment.TickCount64;
                            delay = Math.Max(_retryAfterTicks, _lastStartTicks + _o.MinIntervalMs + _extraDelayMs) - now;
                            if (delay <= 0)
                            {
                                _lastStartTicks = now;
                                _active++;
                                granted = true;
                                return true;
                            }
                        }
                        await Task.Delay((int)Math.Min(delay, 1000), ct).ConfigureAwait(false);
                    }
                }
                finally { _pace.Release(); }
            }
            finally { if (!granted) _slots.Release(); }
        }
    }

    public void Release()
    {
        lock (_sync)
        {
            _active--;
            if (_active < _limit) SignalCapacity();
        }
        _slots.Release();
    }

    /// <summary>Запрос прошёл — сбрасываем счётчик отказов и потихоньку разгоняемся обратно.</summary>
    public void ReportSuccess(long elapsedMs = 0)
    {
        lock (_sync)
        {
            _consecutiveFailures = 0;
            if (elapsedMs >= 5000) SlowDown();
            else if (elapsedMs >= 2000) _fast = 0;
            else if (_limit < _o.MaxParallel && ++_fast >= Math.Max(4, _limit / 2))
            {
                _fast = 0;
                _limit = Math.Min(_o.MaxParallel, _limit + Math.Max(1, _limit / 2));
                SignalCapacity();
            }
            _extraDelayMs = _extraDelayMs > 50 ? (int)(_extraDelayMs * 0.7) : 0;
        }
    }

    public void ReportServiceFailure(string reason, CancellationToken ct, TimeSpan? retryAfter = null)
    {
        lock (_sync)
        {
            if (ct.IsCancellationRequested || GaveUp) return;
            SlowDown();
            _extraDelayMs = Math.Min(_extraDelayMs * 2 + 100, 3000);
            if (retryAfter is { } delay && delay > TimeSpan.Zero)
            {
                if (_o.BreakerMaxWaitMin > 0 && delay > TimeSpan.FromMinutes(_o.BreakerMaxWaitMin))
                {
                    GaveUp = true;
                    CloseBreaker();
                    _log("Пауза, запрошенная API, превышает лимит ожидания. Очередь остановлена.", LogLevel.Warn);
                    return;
                }
                _retryAfterTicks = Math.Max(_retryAfterTicks, Environment.TickCount64 + (long)delay.TotalMilliseconds);
            }
            if (++_consecutiveFailures < _o.BreakerFailures || _breaker != null) return;
            _breaker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            BreakerTrips++;
        }
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        _ = HealAsync(linked);
        _log($"⏳ CRM временно недоступна ({reason}). Жду восстановления, затем продолжу.", LogLevel.Warn);
        _status?.Invoke("⏳ Жду восстановления CRM...");
    }

    /// <summary>Ошибка не сетевая (сервер осмысленно отказал) — предохранителя не касается.</summary>
    public void ReportRejected() { lock (_sync) _consecutiveFailures = 0; }

    private async Task HealAsync(CancellationTokenSource linked)
    {
        using var lifetime = linked;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        if (_o.BreakerMaxWaitMin > 0) budget.CancelAfter(TimeSpan.FromMinutes(_o.BreakerMaxWaitMin));
        var ct = budget.Token;
        var started = DateTime.UtcNow;
        int delaySec = _o.BreakerCooldownSec;

        try
        {
            while (true)
            {
                _log($"   ⏳ Проверю сервис через {delaySec} c...", LogLevel.Dim);
                await Task.Delay(TimeSpan.FromSeconds(delaySec), ct).ConfigureAwait(false);

                long remaining;
                lock (_sync) remaining = _retryAfterTicks - Environment.TickCount64;
                while (remaining > 0)
                {
                    await Task.Delay((int)Math.Min(remaining, 300000), ct).ConfigureAwait(false);
                    lock (_sync) remaining = _retryAfterTicks - Environment.TickCount64;
                }

                bool alive;
                try { alive = await _probe(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { alive = false; }

                var waited = (int)(DateTime.UtcNow - started).TotalSeconds;

                ct.ThrowIfCancellationRequested();
                if (alive)
                {
                    StalledSeconds += waited;
                    Volatile.Write(ref _extraDelayMs, 1000);   // возвращаемся мягко, не залпом
                    CloseBreaker();
                    _log($"✅ Сервис ожил (простой {waited / 60:00}:{waited % 60:00}). Продолжаю с места остановки.",
                         LogLevel.Ok);
                    _status?.Invoke("▶ Сервис ожил, продолжаю...");
                    return;
                }

                delaySec = Math.Min(delaySec * 2, 300);
            }
        }
        catch (OperationCanceledException)
        {
            if (!linked.IsCancellationRequested)
            {
                lock (_sync) GaveUp = true;
                StalledSeconds += (int)(DateTime.UtcNow - started).TotalSeconds;
                _log("Истёк лимит ожидания CRM. Останавливаю очередь.", LogLevel.Warn);
            }
            CloseBreaker();
        }
    }

    private void CloseBreaker()
    {
        TaskCompletionSource<bool>? b;
        lock (_sync)
        {
            b = _breaker;
            _breaker = null;
            SignalCapacity();
            _consecutiveFailures = 0;
        }
        b?.TrySetResult(true);
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        CloseBreaker();
        _slots.Dispose();
        _pace.Dispose();
    }
}
