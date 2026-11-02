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
///  • повторяемые сбои (5xx, обрыв, «сервер занят») перевыпускаются с растущей паузой;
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

        var tasks = new Task[workers];
        for (int i = 0; i < workers; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                while (true)
                {
                    if (ct.IsCancellationRequested) return;
                    if (Volatile.Read(ref fatal) != null) return;
                    if (throttle.GaveUp) return;
                    if (!queue.TryDequeue(out var job)) return;

                    // Пауза пользователя. Блокирующее ожидание внутри воркера — как и раньше.
                    pauseGate.Wait(ct);
                    if (ct.IsCancellationRequested) return;

                    try
                    {
                        await ProcessAsync(token, job, buildRequest, throttle, ct).ConfigureAwait(false);
                    }
                    catch (FatalApiException fx)
                    {
                        Interlocked.CompareExchange(ref fatal, fx.Message, null);
                        job.State = "err";
                        job.Error = fx.Message;
                        onJobDone(job);
                        return;
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex)
                    {
                        // Ни одна неожиданная ошибка не должна убивать воркер и терять очередь.
                        job.State = "err";
                        job.Error = $"{ex.GetType().Name}: {ex.Message}";
                    }

                    onJobDone(job);
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        if (Volatile.Read(ref fatal) is { } f) throw new FatalApiException(f);
    }

    private async Task ProcessAsync(string token, ApiJob job,
                                    Func<ApiJob, ProjectCreateRequest> buildRequest,
                                    ApiThrottle throttle, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= _o.MaxAttempts; attempt++)
        {
            job.Attempts = attempt;

            if (!await throttle.WaitTurnAsync(ct).ConfigureAwait(false))
            {
                // Сервис так и не поднялся — задание не трогали, отметим и выйдем.
                job.State = "skipped";
                job.Error = "сервис недоступен";
                return;
            }

            var request = buildRequest(job);
            ApiCallResult r;
            try
            {
                r = await _api.CreateProjectAsync(token, request, _o.AttemptTimeoutSec, ct)
                              .ConfigureAwait(false);
            }
            finally
            {
                throttle.Release();
            }

            switch (r.Kind)
            {
                case ApiResultKind.Success:
                    throttle.ReportSuccess();
                    job.State = "ok";
                    job.Error = null;
                    return;

                case ApiResultKind.Rejected:
                    // Сервер ответил и отказал по существу — повтор ничего не изменит.
                    throttle.ReportRejected();
                    job.State = "err";
                    job.Error = r.Error;
                    return;

                case ApiResultKind.Fatal:
                    throw new FatalApiException(r.Error);

                case ApiResultKind.Unknown:
                    // Таймаут. Могло создаться, могло нет — решит сверка.
                    throttle.ReportServiceFailure(r.Error ?? "таймаут", ct);
                    job.State = "unknown";
                    job.Error = r.Error;
                    return;

                case ApiResultKind.Retryable:
                default:
                    throttle.ReportServiceFailure(r.Error ?? "сбой", ct);
                    if (attempt >= _o.MaxAttempts)
                    {
                        job.State = "err";
                        job.Error = r.Error;
                        return;
                    }
                    await Task.Delay(BackoffMs(attempt), ct).ConfigureAwait(false);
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
