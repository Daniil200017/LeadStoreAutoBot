using System.Text;
using LeadStoreAutoBot.Models;
using LeadStoreAutoBot.Models.Api;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Прогон движка создания проектов против <see cref="FlakyApiSimulator"/>.
/// Запуск: <c>LeadStoreAutoBot.exe --selftest-api</c>, отчёт в <c>api_selftest.txt</c>.
///
/// Проверяем ровно то, ради чего писалась вся обвязка:
///   1. НИЧЕГО НЕ ПРИДУМАНО — всё, что мы засчитали как "ok", реально есть на сервере.
///   2. НИЧЕГО НЕ ПОТЕРЯНО — всё, что сервер создал, у нас помечено "ok" (а не "ошибка").
///   3. НЕТ ДУБЛЕЙ — на каждое имя не больше одного созданного проекта.
///   4. Предохранитель отработал и прогон не встал колом.
/// </summary>
public static class ApiSelfTest
{
    /// <param name="sink">
    /// Куда дублировать вывод в реальном времени. Нужно чтобы запускать проверку
    /// прямо из окна приложения и видеть ход дела в обычном логе, а не в txt-файле.
    /// </param>
    public static async Task<string> RunAsync(int rows = 60, int parallel = 5,
                                              int minIntervalMs = 120, int timeoutSec = 25,
                                              bool healthy = false,
                                              Action<string, LogLevel>? sink = null)
    {
        var sb = new StringBuilder();
        void Log(string s, LogLevel lvl = LogLevel.Info)
        {
            lock (sb) sb.AppendLine(s);
            sink?.Invoke(s, lvl);
        }

        // Один и тот же seed для всех режимов — иначе сравнение скорости бессмысленно:
        // сервис должен падать в одних и тех же местах.
        // healthy = сервис в порядке: показывает чистый выигрыш от параллельности.
        var sim = healthy
            ? new FlakyApiSimulator(seed: 20260821)
              { PTimeout = 0, PServerError = 0, PReject = 0, PGoDown = 0 }
            : new FlakyApiSimulator(seed: 20260821);
        var res = new ResilienceOptions
        {
            MaxParallel = parallel,
            MinIntervalMs = minIntervalMs,
            MaxAttempts = 4,
            AttemptTimeoutSec = timeoutSec,
            BreakerFailures = 5,
            BreakerCooldownSec = 2,
            BreakerMaxWaitMin = 3,
        }.Sanitized();

        var operators = new[] { ("B1", "rt"), ("B2", "bl"), ("B3", "mt") };

        var jobs = new List<ApiJob>();
        for (int r = 1; r <= rows; r++)
        {
            var rec = new PhoneRecord { RowNum = r, Site = $"site{r}.ru", Op = $"7900000{r:0000}" };
            foreach (var (prefix, src) in operators)
            {
                jobs.Add(new ApiJob
                {
                    Rec = rec, RowNum = r, Phone = rec.Op, Ptype = "O",
                    OpPrefix = prefix, OpSrc = src,
                    BaseName = $"{rec.Op}_{rec.Site}_O",
                });
            }
        }

        Log($"Заданий: {jobs.Count} (строк {rows} × операторов {operators.Length})");
        Log($"Режим: параллельность {res.MaxParallel}, интервал {res.MinIntervalMs} мс, таймаут {res.AttemptTimeoutSec} c");
        Log($"Сервис: {(healthy ? "здоровый" : "падающий (таймауты, 502, окна недоступности)")}");
        Log("");

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        using var pauseGate = new ManualResetEventSlim(true);
        using var throttle = new ApiThrottle(res, c => sim.PingAsync("t", 5, c), Log);

        var batch = new ApiBatchRunner(sim, res, Log);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        ProjectCreateRequest Build(ApiJob j) => new()
        {
            Type = "calls", Src = j.OpSrc, Name = j.BaseName,
            Limit = 3, Content = j.Phone, Status = 1, Tag = "test", Workdays = "12345",
        };

        int doneCount = 0;
        await batch.RunAsync("token", jobs, Build, throttle, pauseGate,
                             _ => Interlocked.Increment(ref doneCount), ct);

        var pass1 = jobs.Count(j => j.State == "ok");
        await ApiRecovery.RunAsync(jobs, res.MaxAttempts, throttle,
            async (_, _) =>
            {
                var verify = await ApiRecovery.ReadAsync(
                    () => sim.GetExistingProjectsAsync("token", 1, 30, null, ct),
                    _ => true, (seconds, _) => Log($"Повтор сверки через {seconds} с"), ct);
                foreach (var j in jobs.Where(j => j.State == "unknown"))
                    if (verify.FullNames.Contains(j.FullName)) j.State = "ok";
                return true;
            },
            retry => batch.RunAsync("token", retry, Build, throttle, pauseGate, _ => { }, ct), ct);

        sw.Stop();

        // ── Проверки ─────────────────────────────────────────────────────
        var final = await sim.GetExistingProjectsAsync("token", 40, 30, null, ct);
        var claimedOk = jobs.Where(j => j.State == "ok").Select(j => j.FullName).ToHashSet();
        var reallyOnServer = final.FullNames;

        var phantom = claimedOk.Except(reallyOnServer).ToList();          // придумали
        var lost    = reallyOnServer.Except(claimedOk).ToList();          // потеряли
        var dupes   = sim.DuplicateCount;

        Log("");
        Log("══════════════ ИТОГ ══════════════");
        Log($"Время:                    {sw.Elapsed.TotalSeconds:F1} c");
        Log($"Вызовов к API:            {sim.CallCount}");
        Log($"  из них таймаутов:       {sim.TimeoutCount}");
        Log($"  из них 5xx:             {sim.ErrorCount}");
        Log($"Сервис ложился:           {sim.DownWindows} раз");
        Log($"Предохранитель срабатывал:{throttle.BreakerTrips} раз, простой {throttle.StalledSeconds} c");
        Log("");
        Log($"Заданий всего:            {jobs.Count}");
        Log($"Создано после фазы 1:     {pass1}");
        Log($"Не подтверждено:          {jobs.Count(j => j.State == "unknown")}");
        Log($"Отклонено по данным:      {jobs.Count(j => j.State == "err")}");
        Log($"Засчитано ok в итоге:     {claimedOk.Count}");
        Log($"Реально на сервере:       {reallyOnServer.Count}");
        Log("");
        Log($"[{(phantom.Count == 0 ? "OK  " : "FAIL")}] Придуманных (ok, но нет на сервере): {phantom.Count}");
        foreach (var p in phantom.Take(5)) Log($"        {p}");
        Log($"[{(lost.Count == 0 ? "OK  " : "FAIL")}] Потерянных (есть на сервере, а мы не знаем): {lost.Count}");
        foreach (var l in lost.Take(5)) Log($"        {l}");
        Log($"[{(dupes == 0 ? "OK  " : "FAIL")}] Дублей на сервере: {dupes}");
        Log($"[{(claimedOk.Count == jobs.Count ? "OK  " : "ВНИМ")}] Доведено до конца: " +
            $"{claimedOk.Count}/{jobs.Count}" + (throttle.GaveUp ? " (сервис не поднялся)" : ""));

        bool pass = phantom.Count == 0 && lost.Count == 0 && dupes == 0 && doneCount == jobs.Count
            && (!healthy || claimedOk.Count == jobs.Count) && !throttle.GaveUp;
        Log("");
        Log(!pass ? "РЕЗУЛЬТАТ: ЕСТЬ РАСХОЖДЕНИЯ ❌" :
            claimedOk.Count == jobs.Count ? "РЕЗУЛЬТАТ: ВСЁ СОШЛОСЬ ✅" :
            "РЕЗУЛЬТАТ: сверка совпала, есть незавершённые или отклонённые карточки");

        return sb.ToString();
    }

    /// <summary>
    /// Сценарий «пользователь нажал Стоп посреди прогона».
    /// Проверяем что: (а) остановка происходит быстро, (б) ничего не засчитано
    /// сверх реально созданного, (в) недоделанные задания остались недоделанными
    /// и их можно продолжить.
    /// </summary>
    public static async Task<string> RunCancelScenarioAsync(int rows = 80, int parallel = 5,
                                                            Action<string, LogLevel>? sink = null)
    {
        var sb = new StringBuilder();
        void Log(string s, LogLevel lvl = LogLevel.Info)
        {
            lock (sb) sb.AppendLine(s);
            sink?.Invoke(s, lvl);
        }

        var sim = new FlakyApiSimulator(seed: 777);
        var res = new ResilienceOptions
        {
            MaxParallel = parallel, MinIntervalMs = 5, MaxAttempts = 3,
            AttemptTimeoutSec = 5, BreakerFailures = 5, BreakerCooldownSec = 2, BreakerMaxWaitMin = 1,
        }.Sanitized();

        var jobs = new List<ApiJob>();
        for (int r = 1; r <= rows; r++)
        {
            var rec = new PhoneRecord { RowNum = r, Site = $"s{r}.ru", Op = $"7911000{r:0000}" };
            foreach (var (prefix, src) in new[] { ("B1", "rt"), ("B2", "bl"), ("B3", "mt") })
                jobs.Add(new ApiJob
                {
                    Rec = rec, RowNum = r, Phone = rec.Op, Ptype = "O",
                    OpPrefix = prefix, OpSrc = src, BaseName = $"{rec.Op}_{rec.Site}_O",
                });
        }

        using var cts = new CancellationTokenSource();
        using var pauseGate = new ManualResetEventSlim(true);
        using var throttle = new ApiThrottle(res, c => sim.PingAsync("t", 5, c), Log);
        var batch = new ApiBatchRunner(sim, res, Log);

        ProjectCreateRequest Build(ApiJob j) => new()
        {
            Type = "calls", Src = j.OpSrc, Name = j.BaseName,
            Limit = 3, Content = j.Phone, Status = 1, Tag = "t", Workdays = "12345",
        };

        // Журнал: пишем как в бою, чтобы проверить что он переживает обрыв
        var testPath = System.IO.Path.GetTempFileName();
        using var journal = RunJournal.Start("selftest-sheet", "selftest-tag", jobs.Count, path: testPath);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        _ = Task.Run(async () => { await Task.Delay(2500); cts.Cancel(); });

        try
        {
            await batch.RunAsync("token", jobs, Build, throttle, pauseGate,
                                 j => journal.Record(j.FullName, j.RowNum, j.State, j.Error), cts.Token);
        }
        catch (OperationCanceledException) { Log("Прогон прерван (ожидаемо)."); }
        sw.Stop();

        // Сверка после Стопа — своим токеном, как в боевом коде
        var verify = await sim.GetExistingProjectsAsync("token", 40, 30, null, CancellationToken.None);
        foreach (var j in jobs.Where(j => j.State is "err" or "unknown"))
            if (verify.FullNames.Contains(j.FullName)) j.State = "ok";

        var claimedOk = jobs.Where(j => j.State == "ok").Select(j => j.FullName).ToHashSet();
        var phantom   = claimedOk.Except(verify.FullNames).ToList();
        var lost      = verify.FullNames.Except(claimedOk).ToList();
        int untouched = jobs.Count(j => j.State is "" or "skipped");

        // Журнал должен уметь отдать прерванный прогон
        journal.Dispose();
        var unfinished = RunJournal.FindUnfinished(testPath);

        Log("");
        Log("══════════ СЦЕНАРИЙ «СТОП ПОСРЕДИ ПРОГОНА» ══════════");
        Log($"Заданий:                  {jobs.Count}");
        Log($"Стоп дан через:           2,5 c, реально встали за {sw.Elapsed.TotalSeconds:F1} c");
        Log($"Успели создать:           {verify.FullNames.Count}");
        Log($"Засчитано ok:             {claimedOk.Count}");
        Log($"Осталось необработанных:  {untouched}");
        Log("");
        Log($"[{(phantom.Count == 0 ? "OK  " : "FAIL")}] Придуманных: {phantom.Count}");
        Log($"[{(lost.Count == 0 ? "OK  " : "FAIL")}] Потерянных: {lost.Count}");
        Log($"[{(unfinished != null ? "OK  " : "FAIL")}] Журнал видит прерванный прогон: " +
            (unfinished != null ? $"да, записей {unfinished.Done.Count}" : "НЕТ"));
        Log($"[{(sw.Elapsed.TotalSeconds < 20 ? "OK  " : "FAIL")}] Остановка не залипла");

        bool pass = phantom.Count == 0 && lost.Count == 0 && unfinished != null && sw.Elapsed.TotalSeconds < 20;
        Log("");
        Log(pass ? "РЕЗУЛЬТАТ: СТОП ОТРАБОТАЛ ЧИСТО ✅" : "РЕЗУЛЬТАТ: ПРОБЛЕМА СО СТОПОМ ❌");

        System.IO.File.Delete(testPath);
        return sb.ToString();
    }
}
