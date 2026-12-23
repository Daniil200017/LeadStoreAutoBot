using System.Net;
using System.Net.Http;
using System.Text;
using LeadStoreAutoBot.Models;
using LeadStoreAutoBot.Models.Api;

namespace LeadStoreAutoBot.Services;

// --selftest-api regression. Только локальные ответы, без сети и рабочего журнала.
internal static class ApiRegressionTests
{
    private sealed class Reply(Func<int, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
            => send(Interlocked.Increment(ref Calls), ct);
    }

    private static HttpResponseMessage Response(int status, string body = "")
        => new((HttpStatusCode)status) { Content = new StringContent(body) };

    private static ApiJob Job(int i) => new()
    {
        Rec = new PhoneRecord { RowNum = i }, RowNum = i, BaseName = $"test_{i}",
        OpPrefix = "B1", OpSrc = "rt", Phone = "70000000000", Ptype = "O"
    };

    public static async Task<string> RunAsync()
    {
        var report = new StringBuilder();
        void Check(bool success, string label)
        {
            if (!success) throw new InvalidOperationException(label);
            report.AppendLine("OK " + label);
        }
        var options = new ResilienceOptions { MaxParallel = 32, MaxAttempts = 4, MinIntervalMs = 1 };
        using var gate = new ManualResetEventSlim(true);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = budget.Token;
        static void Log(string message, LogLevel level) { }
        using var throttle = new ApiThrottle(options, _ => Task.FromResult(true), Log);
        Task Send(Reply reply, ApiJob[] jobs, CancellationToken token) =>
            new ApiBatchRunner(new ProstatsApi(reply), options, Log).RunAsync("sim", jobs,
                j => new ProjectCreateRequest { Name = j.BaseName }, throttle, gate, _ => { }, token);

        var denied = new Reply((_, _) => Task.FromResult(Response(403)));
        var queue = Enumerable.Range(1, 180).Select(Job).ToArray();
        bool fatal = false;
        try { await Send(denied, queue, ct); }
        catch (FatalApiException) { fatal = true; }
        Check(fatal && denied.Calls == 1 && queue.Count(j => j.State == "") == 179, "403 останавливает очередь после одного запроса");

        foreach (var code in new[] { 408, 500, 502, 503, 504, 200 })
        {
            var reply = new Reply((_, _) => Task.FromResult(Response(code, "<br>Fatal error")));
            var r = await new ProstatsApi(reply).CreateProjectAsync("sim", new(), 5, ct);
            Check(r.Kind == ApiResultKind.Unknown, $"HTTP {code} без подтверждения");
        }
        var lost = new Reply((_, _) => throw new HttpRequestException("lost response"));
        var job = Job(1);
        await Send(lost, [job], ct);
        Check(lost.Calls == 1 && job.State == "unknown", "Обрыв после POST без немедленного повтора");
        int checks = 0, writes = 0;
        var verified = await ApiRecovery.RunAsync([job], 4, throttle,
            (_, _) => Task.FromResult(++checks == 1), _ => { writes++; return Task.CompletedTask; }, ct);
        Check(!verified && checks == 2 && writes == 0, "Сбой второй сверки блокирует повтор");
        checks = 0;
        await ApiRecovery.RunAsync([job], 4, throttle, (_, _) =>
        {
            if (++checks == 2) job.State = "ok";
            return Task.FromResult(true);
        }, _ => { writes++; return Task.CompletedTask; }, ct);
        Check(writes == 0 && job.State == "ok", "Карточка появилась с задержкой, дубля нет");

        const string ok = "{\"status\":\"success\"}";
        var after = new Reply((i, _) =>
        {
            if (i > 1) return Task.FromResult(Response(200, ok));
            var rate = Response(429);
            rate.Headers.RetryAfter = new(TimeSpan.FromSeconds(2));
            return Task.FromResult(rate);
        });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        job = Job(2);
        await Send(after, [job], ct);
        Check(after.Calls == 2 && job.State == "ok" && clock.ElapsedMilliseconds >= 1950, "429 с Retry-After");

        var cancel = new Reply(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Response(200, ok);
        });
        using var stop = new CancellationTokenSource(250);
        job = Job(3);
        await Send(cancel, [job], stop.Token);
        Check(cancel.Calls == 1 && job.State == "unknown", "Стоп во время отправки сохраняет неопределённый статус");
        Check(BotRunner.CellColor([job]) == "" && BotRunner.CellColor([new ApiJob
        {
            Rec = job.Rec, RowNum = 3, BaseName = "other", OpPrefix = "B2", OpSrc = "bl",
            Phone = job.Phone, Ptype = "M", State = "ok"
        }]) == "yellow", "Независимая окраска телефонов");
        Check(BotRunner.IsExistingPhoneRejected("Номер 70000000000 уже есть в проекте 123", job.Phone)
            && !BotRunner.IsExistingPhoneRejected("Номер 71111111111 уже есть в проекте 123", job.Phone),
            "Дубль определяется по конкретному номеру");
        gate.Reset();
        using var pauseStop = new CancellationTokenSource(150);
        await Send(denied, [Job(4)], pauseStop.Token);
        Check(denied.Calls == 1, "Стоп на паузе не отправляет запросов");
        return report.AppendLine("РЕЗУЛЬТАТ: OK").ToString();
    }
}
