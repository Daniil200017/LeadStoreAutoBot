using System.Collections.Concurrent;
using LeadStoreAutoBot.Models.Api;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Поддельный CRM-API, который ведёт себя как больной prostats: таймаутит,
/// отдаёт 502, «ложится» целыми окнами и иногда молча создаёт проект,
/// хотя ответ до клиента не дошёл.
///
/// Нужен чтобы проверять живучесть без боевого сервиса:
///   LeadStoreAutoBot.exe --selftest-api
/// Результат — <c>api_selftest.txt</c> рядом с exe.
///
/// Главная проверяемая инварианта: сколько проектов реально лежит «на сервере»,
/// столько же должно быть засчитано в итоге. Ни одного потерянного, ни одного
/// придуманного.
/// </summary>
public sealed class FlakyApiSimulator : IProjectApi
{
    private readonly Random _rnd;
    private readonly object _sync = new();

    /// <summary>Что «сервер» реально создал — эталон для проверки.</summary>
    public ConcurrentDictionary<string, byte> Created { get; } = new();

    public int DuplicateCount;
    private void Store(string name)
    {
        if (!Created.TryAdd(name, 1)) Interlocked.Increment(ref DuplicateCount);
    }
    public int CallCount;
    public int TimeoutCount;
    public int ErrorCount;
    public int DownWindows;

    private DateTime _downUntil = DateTime.MinValue;

    // Вероятности (0..1)
    public double PTimeout { get; init; } = 0.10;
    public double PServerError { get; init; } = 0.12;
    public double PReject { get; init; } = 0.02;
    /// <summary>Шанс что сервис «ляжет» целиком на несколько секунд.</summary>
    public double PGoDown { get; init; } = 0.02;
    public int DownSeconds { get; init; } = 6;
    /// <summary>Если таймаут — шанс что проект всё-таки создался на той стороне.</summary>
    public double PTimeoutStillCreates { get; init; } = 0.5;

    /// <summary>
    /// Сколько «думает» сервер над обычным запросом. Реальный prostats отвечает
    /// сотни миллисекунд — без этого распараллеливать нечего и замер скорости врёт.
    /// </summary>
    public int LatencyMinMs { get; init; } = 250;
    public int LatencyMaxMs { get; init; } = 1200;

    /// <summary>
    /// Во сколько раз сжимаем ожидание таймаута. Реальный таймаут в 25-40 с
    /// делал бы самопроверку получасовой, но относительную разницу между
    /// коротким и длинным таймаутом сжатие сохраняет.
    /// </summary>
    public int TimeoutCompression { get; init; } = 8;

    public FlakyApiSimulator(int seed = 12345) => _rnd = new Random(seed);

    private double Next() { lock (_sync) return _rnd.NextDouble(); }

    private bool IsDown
    {
        get { lock (_sync) return DateTime.UtcNow < _downUntil; }
    }

    public async Task<ApiCallResult> CreateProjectAsync(string token, ProjectCreateRequest request,
                                                        int timeoutSec, CancellationToken ct)
    {
        Interlocked.Increment(ref CallCount);

        int latency;
        lock (_sync) latency = _rnd.Next(LatencyMinMs, LatencyMaxMs);
        await Task.Delay(latency, ct);

        var name = $"{SrcToPrefix(request.Src)}_{request.Name}";

        if (IsDown)
        {
            Interlocked.Increment(ref ErrorCount);
            return ApiCallResult.Timeout("HTTP 502 (симулятор: сервис лежит)");
        }

        if (Next() < PGoDown)
        {
            lock (_sync) { _downUntil = DateTime.UtcNow.AddSeconds(DownSeconds); DownWindows++; }
            Interlocked.Increment(ref ErrorCount);
            return ApiCallResult.Timeout("HTTP 502 (симулятор: сервис только что лёг)");
        }

        if (Next() < PTimeout)
        {
            Interlocked.Increment(ref TimeoutCount);
            // Зависший запрос СТОИТ ВРЕМЕНИ — именно поэтому короткий таймаут выгоднее длинного.
            await Task.Delay(Math.Max(50, timeoutSec * 1000 / Math.Max(1, TimeoutCompression)), ct);
            // Половина таймаутов — запрос всё-таки дошёл и проект создан.
            if (Next() < PTimeoutStillCreates) Store(name);
            return ApiCallResult.Timeout($"таймаут {timeoutSec} c (симулятор)");
        }

        if (Next() < PServerError)
        {
            Interlocked.Increment(ref ErrorCount);
            return ApiCallResult.Timeout("HTTP 503 (симулятор)");
        }

        if (Next() < PReject)
            return ApiCallResult.Reject("симулятор: некорректные данные проекта");

        Store(name);
        return ApiCallResult.Ok(null);
    }

    public Task<ExistingProjectsSnapshot> GetExistingProjectsAsync(string token, CancellationToken ct = default)
        => GetExistingProjectsAsync(token, 3, 30, null, ct);

    public async Task<ExistingProjectsSnapshot> GetExistingProjectsAsync(
        string token, int attempts, int timeoutSec, Action<string>? onRetry, CancellationToken ct)
    {
        for (int i = 1; i <= Math.Max(1, attempts); i++)
        {
            await Task.Delay(30, ct);
            if (!IsDown && Next() > 0.2)
            {
                var snap = new ExistingProjectsSnapshot();
                foreach (var name in Created.Keys)
                {
                    snap.FullNames.Add(name);
                    var idx = name.IndexOf('_');
                    if (idx > 0) snap.BaseNames.Add(name[(idx + 1)..]);
                }
                return snap;
            }
            onRetry?.Invoke($"симулятор: список не отдался, попытка {i}/{attempts}");
            if (i < attempts) await Task.Delay(200, ct);
        }
        throw new InvalidOperationException("симулятор: список проектов недоступен");
    }

    public async Task<bool> PingAsync(string token, int timeoutSec, CancellationToken ct)
    {
        await Task.Delay(20, ct);
        return !IsDown;
    }

    private static string SrcToPrefix(string src) => src switch
    {
        "rt" => "B1",
        "bl" => "B2",
        "mt" => "B3",
        _    => "B0",
    };
}
