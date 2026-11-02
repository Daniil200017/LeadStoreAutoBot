using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LeadStoreAutoBot.Models;
using LeadStoreAutoBot.Resources;
using OpenQA.Selenium;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Замер и проверка визуального режима на поддельной CRM (<see cref="MockCrmServer"/>).
///
/// Проверяем не только «стало быстрее», но и главное:
/// БЫСТРЫЕ ПРОФИЛИ ЗАПОЛНЯЮТ ФОРМУ РОВНО ТАК ЖЕ, как «Бережно».
/// Если ускорение что-то пропускает — тест это поймает, потому что сравниваются
/// данные, реально попавшие в форму (тег, имя, источник, телефон, лимит, дни, операторы).
///
/// Запуск: LeadStoreAutoBot.exe --selftest-selenium  → selenium_selftest.txt
/// </summary>
public static class SeleniumSelfTest
{
    private sealed record Saved(string tag, string name, string src, string phone,
                                string limit, string[] days, string[] ops, string[] regions);

    public static async Task<string> RunAsync(int projectsPerProfile = 3,
                                              bool headless = true,
                                              Action<string, LogLevel>? sink = null)
    {
        var sb = new StringBuilder();
        void Log(string s, LogLevel lvl = LogLevel.Info)
        {
            lock (sb) sb.AppendLine(s);
            sink?.Invoke(s, lvl);
        }

        Log("Поддельная CRM + настоящий SeleniumService. Боевая CRM не трогается.");
        SeleniumService.ValidateSaveResponse(200, "{\"success\":true}");
        SeleniumService.ValidateSaveResponse(200, "{\"status\":\"OK\",\"result\":{\"ids\":[1]}}");
        foreach (var response in new[] { (200, ""), (200, "<html>Login</html>"), (200, "{}"), (503, "unavailable"), (0, "") })
        {
            try
            {
                SeleniumService.ValidateSaveResponse(response.Item1, response.Item2);
                throw new InvalidOperationException("FAIL: неизвестный ответ засчитан как успех");
            }
            catch (UnconfirmedSaveException) { }
        }
        var names = new HashSet<string> { "B1_test", "B2_test" };
        if (!SeleniumService.AnyProjectExists(names, "test") ||
            !SeleniumService.ProjectExists(names, "test", ["B1", "B2"]) ||
            SeleniumService.ProjectExists(names, "test", ["B1", "B2", "B3"]))
            throw new InvalidOperationException("FAIL: проверка префиксов/частичного создания");
        Log("PASS: неизвестные ответы, префиксы операторов и частичное создание.");
        Log($"Проектов на профиль: {projectsPerProfile}, окно браузера: {(headless ? "скрыто" : "видно")}");
        Log("");

        var results = new List<(SeleniumSpeed Speed, double AvgSec, int Fallbacks, List<Saved> Data, string? Error)>();

        foreach (var speed in SeleniumSpeed.All)
        {
            using var mock = new MockCrmServer(slowMs: 400);
            var svc = new SeleniumService
            {
                Speed = speed, Headless = headless,
                Log = (m, l) => Log("      " + m, l),
            };

            double avg = 0;
            int fallbacks = 0;
            var data = new List<Saved>();
            string? error = null;

            try
            {
                await Task.Run(() => svc.Start());

                // Прогреваем страницу, чтобы в замер не попал старт Chrome
                svc.Driver.Navigate().GoToUrl($"{mock.BaseUrl}/admin/visit/rt");
                await Task.Delay(1500);
                // На всякий случай чистим хранилище стенда — вдруг ОС переиспользовала порт
                try { ((IJavaScriptExecutor)svc.Driver).ExecuteScript("window.__clearSaved && window.__clearSaved();"); } catch { }

                var sw = Stopwatch.StartNew();
                for (int i = 1; i <= projectsPerProfile; i++)
                {
                    await Task.Run(() => svc.CreateProject(
                        phone: $"7900000{i:0000}",
                        phoneType: "O",
                        sourceType: "calls",
                        tag: "21.08",
                        regions: new[] { "Брянская обл." },
                        limit: 7,
                        days: new[] { "Пн", "Вт", "Ср", "Чт", "Пт" },
                        site: $"site{i}.ru",
                        siteUrl: mock.BaseUrl,
                        operatorPrefixes: new[] { "B1", "B2", "B3" }));
                }
                sw.Stop();

                avg = sw.Elapsed.TotalSeconds / projectsPerProfile;
                fallbacks = svc.WaitFallbacks;

                var json = (string)((IJavaScriptExecutor)svc.Driver)
                    .ExecuteScript("return JSON.stringify(window.__getSaved ? window.__getSaved() : []);");
                data = JsonSerializer.Deserialize<List<Saved>>(json) ?? new List<Saved>();
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                svc.Quit();
            }

            results.Add((speed, avg, fallbacks, data, error));

            if (error != null) Log($"{speed.Display,-22} ОШИБКА: {error}", LogLevel.Err);
            else Log($"{speed.Display,-22} {avg,6:F1} c/проект   откатов ожидания: {fallbacks}   " +
                     $"записей в форме: {data.Count}", LogLevel.Ok);
        }

        // ── Сравнение ────────────────────────────────────────────────────
        var baseline = results.FirstOrDefault(r => r.Speed.Key == "safe");
        Log("");
        Log("══════════════ ИТОГ ══════════════");

        if (baseline.Error != null || baseline.Data.Count == 0)
        {
            Log("Базовый профиль не отработал — сравнивать не с чем.", LogLevel.Err);
            return sb.ToString();
        }

        Log($"{"Профиль",-22}{"Сек/проект",12}{"Ускорение",12}   Данные");
        bool allMatch = true;

        foreach (var r in results)
        {
            if (r.Error != null)
            {
                Log($"{r.Speed.Display,-22}{"—",12}{"—",12}   ОШИБКА: {r.Error}", LogLevel.Err);
                allMatch = false;
                continue;
            }

            string gain = r.Speed.Key == "safe" ? "базовый"
                        : r.AvgSec > 0.01 ? $"{baseline.AvgSec / r.AvgSec:F1}x" : "—";

            bool same = SameData(baseline.Data, r.Data);
            if (!same) allMatch = false;

            Log($"{r.Speed.Display,-22}{r.AvgSec,12:F1}{gain,12}   {(same ? "совпадают" : "РАСХОДЯТСЯ")}",
                same ? LogLevel.Info : LogLevel.Err);

            if (!same) DumpDiff(baseline.Data, r.Data, Log);
        }

        // Совпадения профилей между собой мало: если ошибка одинаковая во всех трёх,
        // сравнение её не заметит. Поэтому отдельно проверяем, что в форму легло
        // именно то, что просили.
        Log("");
        bool valuesOk = true;
        foreach (var r in results.Where(x => x.Error == null))
        {
            var problems = CheckExpected(r.Data, projectsPerProfile);
            if (problems.Count == 0) continue;
            valuesOk = false;
            Log($"   {r.Speed.Display}: форма заполнена не тем —", LogLevel.Err);
            foreach (var p in problems.Take(6)) Log("      " + p, LogLevel.Err);
        }

        Log($"[{(allMatch ? "OK  " : "FAIL")}] Быстрые профили заполняют форму так же, как «Бережно»");
        Log($"[{(valuesOk ? "OK  " : "FAIL")}] В форму попали именно те значения, что просили");
        allMatch = allMatch && valuesOk;
        Log("");
        Log(allMatch
            ? "РЕЗУЛЬТАТ: ПРОВЕРКИ НА СТЕНДЕ ПРОЙДЕНЫ ✅"
            : "РЕЗУЛЬТАТ: ЕСТЬ РАСХОЖДЕНИЯ — БЫСТРЫЕ ПРОФИЛИ ВКЛЮЧАТЬ НЕЛЬЗЯ ❌");

        return sb.ToString();
    }

    /// <summary>
    /// Проверка ПЛОХОГО пути: у CRM поменялась вёрстка и кнопки «Добавить проект» нет.
    /// Бот обязан не молча упасть с обрезанным сообщением Selenium, а внятно сказать
    /// что случилось, перечислить видимые кнопки и сохранить страницу со скриншотом.
    /// </summary>
    public static async Task<string> RunDiagnosticsScenarioAsync(bool headless = true,
                                                                 Action<string, LogLevel>? sink = null)
    {
        var sb = new StringBuilder();
        void Log(string s, LogLevel lvl = LogLevel.Info)
        {
            lock (sb) sb.AppendLine(s);
            sink?.Invoke(s, lvl);
        }

        Log("Стенд отдаёт страницу БЕЗ кнопки «Добавить проект» — имитируем смену вёрстки CRM.");
        Log("");

        using var mock = new MockCrmServer(slowMs: 300, breakAddButton: true);
        var captured = new List<string>();
        var svc = new SeleniumService
        {
            Speed = SeleniumSpeed.Fast,
            Headless = headless,
            Log = (m, l) => { captured.Add(m); Log("   " + m, l); },
        };

        string? message = null;
        try
        {
            await Task.Run(() => svc.Start());
            await Task.Run(() => svc.CreateProject("79000000001", "O", "calls", "21.08",
                Array.Empty<string>(), 7, new[] { "Пн" }, "site.ru", mock.BaseUrl, new[] { "B1" }));
            Log("Исключения не было — а должно было быть.", LogLevel.Err);
        }
        catch (Exception ex) { message = ex.Message; }
        finally { svc.Quit(); }

        bool clear     = message != null && message.Contains("Добавить проект");
        bool listed    = captured.Any(c => c.Contains("Кнопки, которые видно"));
        bool sawFake   = captured.Any(c => c.Contains("Создать заявку"));
        bool dumped    = captured.Any(c => c.Contains("Сохранил страницу"));

        Log("");
        Log("══════════════ ИТОГ ══════════════");
        Log($"Сообщение об ошибке: {message}");
        Log($"[{(clear    ? "OK  " : "FAIL")}] Ошибка объясняет причину, а не обрубок от Selenium");
        Log($"[{(listed   ? "OK  " : "FAIL")}] Бот перечислил кнопки, которые видит на странице");
        Log($"[{(sawFake  ? "OK  " : "FAIL")}] Среди них есть подменённая «Создать заявку» — селектор можно чинить по логу");
        Log($"[{(dumped   ? "OK  " : "FAIL")}] Страница и скриншот сохранены на диск");
        Log("");
        Log(clear && listed && sawFake && dumped
            ? "РЕЗУЛЬТАТ: ДИАГНОСТИКА РАБОТАЕТ ✅"
            : "РЕЗУЛЬТАТ: ДИАГНОСТИКА НЕПОЛНАЯ ❌");
        return sb.ToString();
    }

    /// <summary>
    /// Проверка отказа: сервер отвечает ошибкой на сохранение. Бот ОБЯЗАН это
    /// заметить и упасть, а не отрапортовать «создано». Именно на этом он
    /// прокололся 2026-08-21: диалог закрывался, а проектов в CRM не было.
    /// </summary>
    public static async Task<string> RunRejectScenarioAsync(bool headless = true,
                                                            Action<string, LogLevel>? sink = null)
    {
        var sb = new StringBuilder();
        void Log(string s, LogLevel lvl = LogLevel.Info)
        {
            lock (sb) sb.AppendLine(s);
            sink?.Invoke(s, lvl);
        }

        Log("Стенд принимает форму, но на сохранение отвечает отказом.");
        Log("");

        using var mock = new MockCrmServer(slowMs: 300, rejectSave: true);
        var svc = new SeleniumService
        {
            Speed = SeleniumSpeed.Fast, Headless = headless,
            Log = (m, l) => Log("   " + m, l),
        };

        string? message = null;
        int saved = -1;
        try
        {
            await Task.Run(() => svc.Start());
            await Task.Run(() => svc.CreateProject("79000000001", "O", "calls", "21.08",
                Array.Empty<string>(), 7, new[] { "Пн" }, "site.ru", mock.BaseUrl, new[] { "B1" }));
            Log("Исключения не было — бот считает, что проект создан.", LogLevel.Err);
        }
        catch (Exception ex) { message = ex.Message; }

        try
        {
            var json = (string)((IJavaScriptExecutor)svc.Driver)
                .ExecuteScript("return JSON.stringify(window.__getSaved ? window.__getSaved() : []);");
            saved = (JsonSerializer.Deserialize<List<Saved>>(json) ?? new()).Count;
        }
        catch { }
        finally { svc.Quit(); }

        bool caught  = message != null && message.Contains("сервер отказал");
        bool nothing = saved == 0;

        Log("");
        Log("══════════════ ИТОГ ══════════════");
        Log($"Сообщение: {message ?? "(исключения не было)"}");
        Log($"Записей на стенде: {saved}");
        Log($"[{(caught  ? "OK  " : "FAIL")}] Бот заметил отказ сервера, а не отрапортовал успех");
        Log($"[{(nothing ? "OK  " : "FAIL")}] На стенде действительно ничего не создалось");
        Log("");
        Log(caught && nothing
            ? "РЕЗУЛЬТАТ: ОТКАЗ СЕРВЕРА НЕ ЗАСЧИТАН КАК УСПЕХ ✅"
            : "РЕЗУЛЬТАТ: БОТ ВСЁ ЕЩЁ ВРЁТ ОБ УСПЕХЕ ❌");
        return sb.ToString();
    }

    public static async Task<string> RunParallelScenarioAsync(bool headless = true)
    {
        using var mock = new MockCrmServer(slowMs: 300);
        var services = Enumerable.Range(0, 4).Select(_ => new SeleniumService
        {
            Speed = SeleniumSpeed.Max,
            Headless = headless,
        }).ToArray();
        try
        {
            foreach (var svc in services) svc.Start();
            var tasks = services.Select((svc, worker) => Task.Run(() =>
            {
                for (int i = 0; i < 1; i++)
                    svc.CreateProject($"79000000{worker}{i:00}", "O", "calls", "08.09",
                        Array.Empty<string>(), 4, ["Пн", "Вт"], $"parallel-{worker}-{i}.ru",
                        mock.BaseUrl, ["B1"]);
                var json = (string)((IJavaScriptExecutor)svc.Driver)
                    .ExecuteScript("return JSON.stringify(window.__getSaved ? window.__getSaved() : []);");
                return (JsonSerializer.Deserialize<List<Saved>>(json) ?? new()).Count;
            })).ToArray();
            var counts = await Task.WhenAll(tasks);
            bool ok = counts.All(c => c == 1);
            return $"Окна: 4; сохранено по окнам: {string.Join(", ", counts)}{Environment.NewLine}" +
                   (ok ? "РЕЗУЛЬТАТ: ПАРАЛЛЕЛЬНЫЕ ОКНА РАБОТАЮТ ✅" : "РЕЗУЛЬТАТ: ОШИБКА ПАРАЛЛЕЛЬНЫХ ОКОН ❌");
        }
        finally
        {
            foreach (var svc in services) svc.Quit();
        }
    }

    public static async Task<string> RunSourceTypesScenarioAsync(bool headless = true)
    {
        await Task.Yield();
        using var mock = new MockCrmServer(slowMs: 200);
        var svc = new SeleniumService { Speed = SeleniumSpeed.Max, Headless = headless };
        try
        {
            svc.Start();
            int i = 0;
            foreach (var source in Constants.SourceTypes)
            {
                i++;
                svc.CreateProject($"790000001{i:00}", "O", source.Value, "08.09",
                    Array.Empty<string>(), 3, ["Пн"], $"source-{i}.ru", mock.BaseUrl, ["B1"]);
            }
            var json = (string)((IJavaScriptExecutor)svc.Driver)
                .ExecuteScript("return JSON.stringify(window.__getSaved ? window.__getSaved() : []);");
            var saved = JsonSerializer.Deserialize<List<Saved>>(json) ?? new();
            var expectedLabels = Constants.SourceTypes.Keys.ToArray();
            bool labelsOk = saved.Select(x => x.src).SequenceEqual(expectedLabels);
            bool contentOk = saved.Select((x, n) => x.phone ==
                (n is 0 or 3 ? $"source-{n + 1}.ru" : $"790000001{n + 1:00}")).All(x => x);
            return $"Источники: {string.Join(" | ", saved.Select(x => x.src))}{Environment.NewLine}" +
                   $"Содержимое сайтов/номеров: {(contentOk ? "верное" : "ОШИБКА")}{Environment.NewLine}" +
                   (labelsOk && contentOk ? "РЕЗУЛЬТАТ: ВСЕ 5 ИСТОЧНИКОВ РАБОТАЮТ ✅" : "РЕЗУЛЬТАТ: ОШИБКА ИСТОЧНИКОВ ❌");
        }
        finally { svc.Quit(); }
    }

    public static async Task<string> RunLiveScenarioAsync(string login, string password, bool headless = true)
    {
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("Не переданы данные тестового аккаунта.");

        string suffix = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string site = $"autobot-live-{suffix}.invalid";
        string testPhone = "79" + (DateTime.Now.Ticks % 1_000_000_000L).ToString("D9");
        string baseName = $"{testPhone}_{site}_O";
        var svc = new SeleniumService { Speed = SeleniumSpeed.Max, Headless = headless };
        try
        {
            await Task.Run(svc.Start);
            await Task.Run(() => svc.Login(login, password, "https://crm.lead.store"));
            try
            {
                await Task.Run(() => svc.CreateProject(testPhone, "O", "calls", "TEST-LIVE",
                    Array.Empty<string>(), 1, ["Пн"], site, "https://crm.lead.store", ["B1"]));
            }
            catch (Exception ex)
            {
                return $"Ошибка: {ex.Message}{Environment.NewLine}Запрос: {svc.GetLastSaveRequestForDiagnostics()}";
            }
            var lookup = new[] { baseName, "B1_" + baseName };
            var names = await Task.Run(() => svc.FindExistingProjectNames("https://crm.lead.store", lookup));
            bool exists = SeleniumService.ProjectExists(names, baseName, ["B1"]);
            return $"Тестовый проект: B1_{baseName}{Environment.NewLine}" +
                   (exists ? "РЕЗУЛЬТАТ: РЕАЛЬНАЯ CRM ПОДТВЕРДИЛА СОЗДАНИЕ ✅"
                           : "РЕЗУЛЬТАТ: ПРОЕКТ НЕ НАЙДЕН ПОСЛЕ СОХРАНЕНИЯ ❌");
        }
        finally { svc.Quit(); }
    }

    public static async Task<string> RunLiveLookupScenarioAsync(string login, string password,
                                                                 string[] names, bool headless = true)
    {
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("Не переданы данные тестового аккаунта.");
        var svc = new SeleniumService { Speed = SeleniumSpeed.Max, Headless = headless };
        try
        {
            await Task.Run(svc.Start);
            await Task.Run(() => svc.Login(login, password, "https://crm.lead.store"));
            var found = await Task.Run(() => svc.FindExistingProjectNames("https://crm.lead.store", names));
            return $"Запрошено: {names.Length}; найдено: {found.Count}{Environment.NewLine}" +
                   string.Join(Environment.NewLine, found.OrderBy(x => x));
        }
        finally { svc.Quit(); }
    }

    /// <summary>Read-only проверка автоопределения большого кабинета.</summary>
    public static async Task<string> RunLiveDetectScenarioAsync(string login, string password,
                                                                 string sourceType, bool headless = true)
    {
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("Не переданы данные тестового аккаунта.");
        var svc = new SeleniumService { Speed = SeleniumSpeed.Max, Headless = headless };
        try
        {
            await Task.Run(svc.Start);
            await Task.Run(() => svc.Login(login, password, "https://crm.lead.store"));
            var uid = await Task.Run(() => svc.GetApiUserId("https://crm.lead.store"));
            var operators = await Task.Run(() => svc.GetAvailableOperatorPrefixes(
                "https://crm.lead.store", sourceType));
            return $"user_id: {uid}{Environment.NewLine}" +
                   $"Источник: {sourceType}{Environment.NewLine}" +
                   $"Доступны: {string.Join(", ", operators)}";
        }
        finally { svc.Quit(); }
    }

    /// <summary>Сверяет содержимое форм с тем, что реально передавали в CreateProject.</summary>
    private static List<string> CheckExpected(List<Saved> data, int expectedCount)
    {
        var bad = new List<string>();
        if (data.Count != expectedCount)
        {
            bad.Add($"сохранено {data.Count} форм вместо {expectedCount}");
            if (data.Count == 0) return bad;
        }

        var wantDays = new[] { "Пн.", "Вт.", "Ср.", "Чт.", "Пт." };
        var wantOps  = new[] { "B1", "B2", "B3" };

        for (int i = 0; i < data.Count; i++)
        {
            var r = data[i];
            int n = i + 1;
            string phone = $"7900000{n:0000}";
            string name  = $"{phone}_site{n}.ru_O";

            if (r.tag != "21.08")   bad.Add($"#{n} тег: '{r.tag}' вместо '21.08'");
            if (r.name != name)     bad.Add($"#{n} имя: '{r.name}' вместо '{name}'");
            if (r.phone != phone)   bad.Add($"#{n} телефон: '{r.phone}' вместо '{phone}'");
            if (r.limit != "7")     bad.Add($"#{n} лимит: '{r.limit}' вместо '7'");
            if (r.src != "Звонки")  bad.Add($"#{n} источник: '{r.src}' вместо 'Звонки'");
            if (!r.days.OrderBy(x => x).SequenceEqual(wantDays.OrderBy(x => x)))
                bad.Add($"#{n} дни: [{string.Join(",", r.days)}] вместо [{string.Join(",", wantDays)}]");
            if (!r.ops.OrderBy(x => x).SequenceEqual(wantOps.OrderBy(x => x)))
                bad.Add($"#{n} операторы: [{string.Join(",", r.ops)}] вместо [{string.Join(",", wantOps)}]");
            if (!r.regions.SequenceEqual(new[] { "Брянская обл." }))
                bad.Add($"#{n} регионы: [{string.Join(",", r.regions)}] вместо [Брянская обл.]");
        }
        return bad;
    }

    /// <summary>Сравнивает наборы заполненных форм, игнорируя порядок галок.</summary>
    private static bool SameData(List<Saved> a, List<Saved> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].tag != b[i].tag) return false;
            if (a[i].name != b[i].name) return false;
            if (a[i].src != b[i].src) return false;
            if (a[i].phone != b[i].phone) return false;
            if (a[i].limit != b[i].limit) return false;
            if (!a[i].days.OrderBy(x => x).SequenceEqual(b[i].days.OrderBy(x => x))) return false;
            if (!a[i].ops.OrderBy(x => x).SequenceEqual(b[i].ops.OrderBy(x => x))) return false;
            if (!a[i].regions.OrderBy(x => x).SequenceEqual(b[i].regions.OrderBy(x => x))) return false;
        }
        return true;
    }

    private static void DumpDiff(List<Saved> a, List<Saved> b, Action<string, LogLevel> log)
    {
        int n = Math.Max(a.Count, b.Count);
        for (int i = 0; i < n; i++)
        {
            var x = i < a.Count ? a[i] : null;
            var y = i < b.Count ? b[i] : null;
            if (x == null) { log($"      #{i + 1}: у «Бережно» записи нет, у быстрого есть", LogLevel.Err); continue; }
            if (y == null) { log($"      #{i + 1}: у быстрого записи нет", LogLevel.Err); continue; }
            if (x.tag   != y.tag)   log($"      #{i + 1} тег:      '{x.tag}' vs '{y.tag}'", LogLevel.Err);
            if (x.name  != y.name)  log($"      #{i + 1} имя:      '{x.name}' vs '{y.name}'", LogLevel.Err);
            if (x.src   != y.src)   log($"      #{i + 1} источник: '{x.src}' vs '{y.src}'", LogLevel.Err);
            if (x.phone != y.phone) log($"      #{i + 1} телефон:  '{x.phone}' vs '{y.phone}'", LogLevel.Err);
            if (x.limit != y.limit) log($"      #{i + 1} лимит:    '{x.limit}' vs '{y.limit}'", LogLevel.Err);
            if (!x.days.OrderBy(s => s).SequenceEqual(y.days.OrderBy(s => s)))
                log($"      #{i + 1} дни:      [{string.Join(",", x.days)}] vs [{string.Join(",", y.days)}]", LogLevel.Err);
            if (!x.ops.OrderBy(s => s).SequenceEqual(y.ops.OrderBy(s => s)))
                log($"      #{i + 1} операторы:[{string.Join(",", x.ops)}] vs [{string.Join(",", y.ops)}]", LogLevel.Err);
        }
    }
}
