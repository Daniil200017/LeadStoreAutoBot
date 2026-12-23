using System.Collections.Concurrent;
using LeadStoreAutoBot.Models;
using LeadStoreAutoBot.Models.Api;

namespace LeadStoreAutoBot.Services;

/// <summary>Токен не принят / доступ закрыт — гонять остальные задания бессмысленно.</summary>
public sealed class FatalApiException : Exception
{
    public FatalApiException(string? message) : base(message ?? "API отклонил доступ") { }
}

/// <summary>
/// Параллельное выполнение пачки заданий на создание проектов.
///
/// Правила, ради которых всё затевалось:
///  • одновременно летит N запросов (настройка), а не один — отсюда ускорение;
///  • явные временные отказы (429, «сервер занят») перевыпускаются с растущей паузой;
///  • ТАЙМАУТ НЕ СЧИТАЕТСЯ НИ УСПЕХОМ, НИ ОШИБКОЙ — помечается unknown и разбирается
///    сверкой с сервером. Повторять его сразу нельзя: запрос мог дойти, будет дубль;
///  • пока сервис лежит, задания не сгорают — они ждут на предохранителе;
///  • Пауза/Стоп работают в любой момент, недоделанные задания остаются с State = "".
/// </summary>
public sealed class ApiBatchRunner
{
    private readonly IProjectApi _api;
    private readonly ResilienceOptions _o;
    private readonly Action<string, LogLevel> _log;

    public ApiBatchRunner(IProjectApi api, ResilienceOptions options, Action<string, LogLevel> log)
    {
        _api = api;
        _o = options;
        _log = log;
    }

    /// <param name="onJobDone">
    /// Вызывается на каждое доделанное задание из ЛЮБОГО потока — должен быть потокобезопасным.
    /// Здесь пишется журнал на диск и дёргаются колбэки UI.
    /// </param>
    public async Task RunAsync(
        string token,
        IReadOnlyList<ApiJob> jobs,
        Func<ApiJob, ProjectCreateRequest> buildRequest,
        ApiThrottle throttle,
        ManualResetEventSlim pauseGate,
        Action<ApiJob> onJobDone,
        CancellationToken ct)
    {
        if (jobs.Count == 0) return;

        var queue = new ConcurrentQueue<ApiJob>(jobs);
        int workers = Math.Max(1, Math.Min(_o.MaxParallel, jobs.Count));

        string? fatal = null;

        // Один настоящий запрос проверяет право записи. При 403 остальные не стартуют.
        // Отмена ожиданий не обрывает уже отправленные запросы при отказе доступа.
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task WorkerAsync(bool firstOnly)
        {
            while (!waiting.IsCancellationRequested && !throttle.GaveUp && queue.TryDequeue(out var job))
            {
                try
                {
                    await ProcessAsync(token, job, buildRequest, throttle, pauseGate, waiting.Token, ct)
                        .ConfigureAwait(false);
                }
                catch (FatalApiException fx)
                {
                    Interlocked.CompareExchange(ref fatal, fx.Message, null);
                    waiting.Cancel();
                    job.State = "err";
                    job.Error = fx.Message;
                }
                catch (OperationCanceledException) when (waiting.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    job.State = "err";
                    job.Error = $"{ex.GetType().Name}: {ex.Message}";
                }
                onJobDone(job);
                if (firstOnly) return;
            }
        }

        await Task.Run(() => WorkerAsync(true)).ConfigureAwait(false);
        if (!waiting.IsCancellationRequested && !throttle.GaveUp && !queue.IsEmpty)
            await Task.WhenAll(Enumerable.Range(0, workers)
                .Select(_ => Task.Run(() => WorkerAsync(false)))).ConfigureAwait(false);

        if (fatal != null) throw new FatalApiException(fatal);
    }

    private async Task ProcessAsync(string token, ApiJob job,
                                    Func<ApiJob, ProjectCreateRequest> buildRequest,
                                    ApiThrottle throttle, ManualResetEventSlim pauseGate,
                                    CancellationToken waiting, CancellationToken ct)
    {
        var request = buildRequest(job);
        for (int attempt = job.Attempts + 1; attempt <= _o.MaxAttempts; attempt++)
        {
            ApiCallResult r;
            while (true)
            {
                pauseGate.Wait(waiting);
                if (!await throttle.WaitTurnAsync(waiting).ConfigureAwait(false))
                {
                    job.State = "skipped";
                    job.Error = "сервис недоступен";
                    return;
                }
                try
                {
                    waiting.ThrowIfCancellationRequested();
                    if (!pauseGate.IsSet || throttle.IsOpen || throttle.GaveUp) continue;
                    job.Attempts = attempt;
                    long started = Environment.TickCount64;
                    try
                    {
                        r = await _api.CreateProjectAsync(token, request, _o.AttemptTimeoutSec, ct)
                                      .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        r = ApiCallResult.Timeout("Отправка прервана, сохранение требует сверки");
                    }
                    catch (Exception ex) when (ex is not FatalApiException)
                    {
                        r = ApiCallResult.Timeout($"Связь прервалась ({ex.GetType().Name})");
                    }
                    if (r.Kind == ApiResultKind.Success)
                        throttle.ReportSuccess(Environment.TickCount64 - started);
                    if (r.Kind == ApiResultKind.Fatal) throw new FatalApiException(r.Error);
                    if (r.Kind is ApiResultKind.Unknown or ApiResultKind.Retryable)
                        throttle.ReportServiceFailure(r.Error ?? "сбой", ct, r.RetryAfter);
                    break;
                }
                finally { throttle.Release(); }
            }

            switch (r.Kind)
            {
                case ApiResultKind.Success:
                    job.State = "ok";
                    job.Error = null;
                    return;

                case ApiResultKind.Rejected:
                    // Сервер ответил и отказал по существу — повтор ничего не изменит.
                    throttle.ReportRejected();
                    job.State = "err";
                    job.Error = r.Error;
                    return;

                case ApiResultKind.Unknown:
                    // Таймаут. Могло создаться, могло нет — решит сверка.
                    job.State = "unknown";
                    job.Error = r.Error;
                    return;

                case ApiResultKind.Retryable:
                default:
                    if (attempt >= _o.MaxAttempts || throttle.GaveUp)
                    {
                        job.State = "skipped";
                        job.Error = r.Error;
                        return;
                    }
                    await Task.Delay(BackoffMs(attempt), waiting).ConfigureAwait(false);
                    continue;
            }
        }
    }

    /// <summary>Экспоненциальная пауза с разбросом — чтобы потоки не ломились синхронно.</summary>
    private static int BackoffMs(int attempt)
    {
        int base_ = Math.Min(1000 * (int)Math.Pow(2, attempt - 1), 20_000);
        return base_ + Random.Shared.Next(0, 400);
    }
}
