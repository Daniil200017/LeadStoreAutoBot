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
    private Task? _healer;
    private long _lastStartTicks;
    private int _consecutiveFailures;
    private int _extraDelayMs;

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
        // 1. Предохранитель. Ждём столько, сколько нужно — прогон не падает, а стоит.
        while (true)
        {
            Task? wait;
            lock (_sync)
            {
                if (GaveUp) return false;
                wait = _breaker?.Task;
            }
            if (wait == null) break;
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }

        await _slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 2. Общий ритм — чтобы N потоков не стартовали залпом.
            await _pace.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                int gap = _o.MinIntervalMs + Volatile.Read(ref _extraDelayMs);
                long since = Environment.TickCount64 - _lastStartTicks;
                if (gap > 0 && since < gap)
                    await Task.Delay((int)(gap - since), ct).ConfigureAwait(false);
                _lastStartTicks = Environment.TickCount64;
            }
            finally { _pace.Release(); }
        }
        catch
        {
            _slots.Release();   // не оставляем слот занятым, если отменили на паузе ритма
            throw;
        }
        return true;
    }

    public void Release() => _slots.Release();

    /// <summary>Запрос прошёл — сбрасываем счётчик отказов и потихоньку разгоняемся обратно.</summary>
    public void ReportSuccess()
    {
        lock (_sync) _consecutiveFailures = 0;
        int cur = Volatile.Read(ref _extraDelayMs);
        if (cur > 0) Volatile.Write(ref _extraDelayMs, cur > 50 ? (int)(cur * 0.7) : 0);
    }

    /// <summary>
    /// Сетевой/серверный сбой. Притормаживаем общий ритм, а при серии отказов
    /// размыкаем предохранитель.
    /// </summary>
    public void ReportServiceFailure(string reason, CancellationToken ct)
    {
        int cur = Volatile.Read(ref _extraDelayMs);
        Volatile.Write(ref _extraDelayMs, Math.Min(cur * 2 + 100, 3000));

        lock (_sync)
        {
            _consecutiveFailures++;
            if (_consecutiveFailures < _o.BreakerFailures || _breaker != null || GaveUp) return;

            _breaker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            BreakerTrips++;
        }

        _log($"⛔ Сервис не отвечает ({reason}). {_o.BreakerFailures} отказов подряд — " +
             $"встаю на паузу и жду восстановления. Ничего не потеряно.", LogLevel.Err);
        _status?.Invoke("⛔ Сервис недоступен, жду...");
        _healer = Task.Run(() => HealAsync(ct), CancellationToken.None);
    }

    /// <summary>Ошибка не сетевая (сервер осмысленно отказал) — предохранителя не касается.</summary>
    public void ReportRejected() { lock (_sync) _consecutiveFailures = 0; }

    private async Task HealAsync(CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        int delaySec = _o.BreakerCooldownSec;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                _log($"   ⏳ Проверю сервис через {delaySec} c...", LogLevel.Dim);
                await Task.Delay(TimeSpan.FromSeconds(delaySec), ct).ConfigureAwait(false);

                bool alive;
                try { alive = await _probe(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { alive = false; }

                var waited = (int)(DateTime.UtcNow - started).TotalSeconds;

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

                if (_o.BreakerMaxWaitMin > 0 &&
                    (DateTime.UtcNow - started).TotalMinutes >= _o.BreakerMaxWaitMin)
                {
                    StalledSeconds += waited;
                    lock (_sync) GaveUp = true;
                    CloseBreaker();
                    _log($"🛑 Сервис не поднялся за {_o.BreakerMaxWaitMin} мин. Останавливаю прогон — " +
                         $"всё, что успели создать, сохранено в историю и в таблицу.", LogLevel.Err);
                    return;
                }

                delaySec = Math.Min(delaySec * 2, 300);
            }
        }
        catch (OperationCanceledException) { CloseBreaker(); }
    }

    private void CloseBreaker()
    {
        TaskCompletionSource<bool>? b;
        lock (_sync)
        {
            b = _breaker;
            _breaker = null;
            _consecutiveFailures = 0;
        }
        b?.TrySetResult(true);
    }

    public void Dispose()
    {
        CloseBreaker();
        _slots.Dispose();
        _pace.Dispose();
    }
}
