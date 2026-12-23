using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using LeadStoreAutoBot.Models;
using LeadStoreAutoBot.Models.Api;
using LeadStoreAutoBot.Resources;

namespace LeadStoreAutoBot.Services;

/// <summary>Параметры запуска бота — то что выбрано в UI.</summary>
public record BotRunOptions
{
    public required string ApiToken    { get; init; }
    public required string Tag         { get; init; }
    public required string Site        { get; init; }
    public required string SourceType  { get; init; }     // sites | calls | sms | retro_sites | retro_calls
    public required int    Limit       { get; init; }
    public required string[] Days      { get; init; }     // ["Пн","Вт",...]
    /// <summary>Выбранные операторы (Prefix, Code). Пустой = дефолт B1/B2/B3.</summary>
    public (string Prefix, string Code)[] Operators { get; init; } = Constants.Operators;
    public required int[]  RegionCodes { get; init; }     // пустой = все
    public required string[] RegionNames { get; init; }   // нужно для Selenium (он ищет по тексту)
    public required bool   SkipDuplicates { get; init; }

    // Источник данных
    public bool   UseManualTable { get; init; }
    public string SheetUrl       { get; init; } = "";
    public int    RangeFrom      { get; init; } = 1;
    public int?   RangeTo        { get; init; }

    // Selenium-специфичное
    public string SiteUrl    { get; init; } = "";
    public bool   UseQuickUrl { get; init; }
    public string QuickUrl   { get; init; } = "";
    public string Login      { get; init; } = "";
    public string Password   { get; init; } = "";

    public required IReadOnlyList<PhoneRecord> Records { get; init; }

    /// <summary>Настройки живучести/параллельности API-режима.</summary>
    public ResilienceOptions? Resilience { get; init; }

    /// <summary>Профиль скорости визуального (Selenium) режима.</summary>
    public SeleniumSpeed? Speed { get; init; }
    public int SeleniumParallel { get; init; } = 1;

    /// <summary>Прерванный прогон, который пользователь согласился продолжить (null — начинаем с нуля).</summary>
    public RunJournal.Snapshot? ResumeFrom { get; init; }
}

/// <summary>Колбэки для отчётов о прогрессе в UI.</summary>
public class BotRunCallbacks
{
    public Action<string, LogLevel>? Log              { get; init; }
    public Action<int, int, int>?    StatsChanged     { get; init; } // created, skipped, errors
    public Action<int, int>?         ProgressChanged  { get; init; } // done, total
    public Action<PhoneRecord, string>? RowStatusChanged { get; init; } // row, status
    public Action<string>?           StatusTextChanged { get; init; }
    /// <summary>
    /// Вызывается после загрузки данных из Google Sheets — UI должен заменить свою таблицу
    /// этими записями (чтобы те же экземпляры PhoneRecord использовались и ботом и UI,
    /// и подсветка строк через RowStatusChanged реально что-то меняла на вкладке Таблица).
    /// Как в Python: self.records = ...; self.table_queue.put("refresh").
    /// </summary>
    public Action<IReadOnlyList<PhoneRecord>>? RowsLoaded { get; init; }
}

/// <summary>
/// Полная оркестрация API-режима — 4 фазы как в Python:
/// 1. Создание + skip_dup
/// 2. Точечная сверка неизвестных
/// 3. Повтор только после двух проверок отсутствия
/// 4. Подсчёт статистики, окраска строк
/// </summary>
public class BotRunner
{
    private readonly IProjectApi _api;
    private CancellationTokenSource? _cts;
    private readonly ManualResetEventSlim _pauseGate = new(true);

    public bool IsRunning { get; private set; }
    public bool IsPaused  { get; private set; }

    public BotRunner(IProjectApi api) { _api = api; }

    internal static string CabinetCacheKey(BotRunOptions opts)
    {
        var identity = opts.UseQuickUrl ? opts.QuickUrl : opts.Login;
        var raw = $"{opts.SiteUrl.TrimEnd('/').ToLowerInvariant()}|{identity}|{opts.ApiToken}|{opts.SourceType}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private static bool TryGetCachedCabinet(BotRunOptions opts, out int userId, out string[] operators)
    {
        var cfg = App.CurrentConfig;
        userId = cfg.ApiCabinetUserId;
        operators = cfg.ApiCabinetOperators ?? Array.Empty<string>();
        return userId > 0
            && operators.Length > 0
            && cfg.ApiCabinetCacheKey == CabinetCacheKey(opts)
            && cfg.ApiCabinetCachedUtc > DateTime.UtcNow.AddDays(-7);
    }

    private static void SaveCabinetCache(BotRunOptions opts, int userId, string[] operators)
    {
        var cfg = App.CurrentConfig;
        cfg.ApiCabinetCacheKey = CabinetCacheKey(opts);
        cfg.ApiCabinetUserId = userId;
        cfg.ApiCabinetOperators = operators;
        cfg.ApiCabinetCachedUtc = DateTime.UtcNow;
        App.Config.Save(cfg);
    }

    /// <summary>Строит подробный текстовый отчёт для истории.</summary>
    private static string BuildDetailsReport(BotRunOptions opts,
        int created, int skipped, int errors,
        int phonesOk, int phonesDup,
        List<string> detailsCreated, List<string> detailsSkipped, List<string> detailsFailed,
        int elapsedSec)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("══════════════════════════════════════════════");
        sb.AppendLine($" Дата:     {DateTime.Now:dd.MM.yyyy HH:mm:ss}");
        sb.AppendLine($" Сайт:     {opts.Site}");
        sb.AppendLine($" Тег:      {opts.Tag}");
        sb.AppendLine($" Источник: {Constants.SourceDisplay(opts.SourceType)}");
        sb.AppendLine($" Лимит:    {opts.Limit}");
        sb.AppendLine($" Время:    {elapsedSec / 60:00}:{elapsedSec % 60:00}");
        sb.AppendLine("══════════════════════════════════════════════");
        sb.AppendLine();
        sb.AppendLine("📊 ИТОГИ");
        sb.AppendLine($"  ✅ Создано проектов:     {created}");
        sb.AppendLine($"  📞 Полностью телефонов:  {phonesOk}");
        sb.AppendLine($"  ⏭  Пропущено (дубли):    {skipped} проектов · {phonesDup} тел.");
        sb.AppendLine($"  ❌ Ошибок:               {errors}");
        sb.AppendLine();

        if (detailsCreated.Count > 0)
        {
            sb.AppendLine($"✅ СОЗДАНО ({detailsCreated.Count}):");
            foreach (var n in detailsCreated) sb.AppendLine($"  • {n}");
            sb.AppendLine();
        }
        if (detailsSkipped.Count > 0)
        {
            sb.AppendLine($"⏭ ПРОПУЩЕНО ({detailsSkipped.Count}):");
            foreach (var n in detailsSkipped) sb.AppendLine($"  • {n}");
            sb.AppendLine();
        }
        if (detailsFailed.Count > 0)
        {
            sb.AppendLine($"❌ НЕ СОЗДАНЫ ({detailsFailed.Count}):");
            foreach (var n in detailsFailed) sb.AppendLine($"  • {n}");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// True если исключение от Selenium означает что браузер мёртв (юзер закрыл / chrome упал).
    /// Используется в Selenium-режиме чтобы не падать всей программой и корректно закончить с покраской.
    /// </summary>
    private static bool IsBrowserDead(Exception ex)
    {
        if (ex is OpenQA.Selenium.NoSuchWindowException) return true;
        if (ex is OpenQA.Selenium.WebDriverException wde)
        {
            var m = (wde.Message ?? "").ToLowerInvariant();
            if (m.Contains("no such window") || m.Contains("target window already closed")
                || m.Contains("session deleted") || m.Contains("not connected to devtools")
                || m.Contains("chrome not reachable") || m.Contains("disconnected")
                || m.Contains("invalid session id") || m.Contains("session not created"))
                return true;
        }
        return false;
    }

    /// <summary>Selenium-режим — открывает Chrome, логинится, заполняет форму создания проекта.</summary>
    public async Task RunSeleniumAsync(BotRunOptions opts, BotRunCallbacks cb)
    {
        if (IsRunning) throw new InvalidOperationException("Бот уже запущен.");

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsRunning = true;
        IsPaused = false;
        _pauseGate.Set();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        const string SEP = "──────────────────────────────────────────────────";
        var log = cb.Log ?? ((_, _) => { });
        var speed = opts.Speed ?? SeleniumSpeed.Safe;
        var selenium = new SeleniumService { Speed = speed, Log = (m, l) => (cb.Log ?? ((_, _) => { }))(m, l) };
        var seleniumWorkers = new List<SeleniumService> { selenium };

        // Объявлены на уровне метода (не внутри try) — чтобы catch (Stop / закрытие браузера)
        // могли вызвать ColorSheetAndSaveHistoryAsync с актуальными статами.
        bool browserClosed = false;
        bool finalizeRan = false;
        var cellStatus = new Dictionary<(int Row, string Ptype), string>();   // "ok" | "err" | "dup"
        List<PhoneRecord> workRecs = new();
        string siteUrlForFinalize = opts.SiteUrl;
        int statsCreated = 0, statsSkipped = 0, statsErrors = 0;
        var failedList = new List<(string Phone, string Type, PhoneRecord Rec)>();
        var detailsCreated = new List<string>();
        var detailsSkipped = new List<string>();
        var detailsFailed  = new List<string>();
        string[] exactLookupNames = Array.Empty<string>();

        try
        {
            // ── Загрузка таблицы ──────────────────────────────────────────
            if (opts.UseManualTable)
            {
                workRecs = ApplyRange(opts.Records.Where(r => r.HasData), opts).ToList();
                if (workRecs.Count == 0)
                {
                    log("❌ Таблица пуста. В ручном режиме нужно заполнить данные на вкладке ТАБЛИЦА.", LogLevel.Err);
                    return;
                }
                log($"📋 Ручной режим: {workRecs.Count} строк", LogLevel.Info);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(opts.SheetUrl))
                {
                    log("❌ Не указана ссылка на Google Таблицу.", LogLevel.Err);
                    return;
                }
                log("📊 Загружаю данные из Google Sheets...", LogLevel.Info);
                cb.StatusTextChanged?.Invoke("📊 Загрузка таблицы...");
                try
                {
                    // Таймаут 60 сек на загрузку таблицы — чтобы не висеть бесконечно
                    using var sheetsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sheetsCts.CancelAfter(TimeSpan.FromSeconds(60));
                    var loaded = await App.Sheets.LoadPhonesAsync(opts.SheetUrl,
                        s => log("  → " + s, LogLevel.Dim), sheetsCts.Token);
                    var rows = loaded.Where(r => r.HasData).ToList();
                    workRecs = ApplyRange(rows, opts).ToList();
                    cb.RowsLoaded?.Invoke(rows);
                    log($"✅ Загружено: {workRecs.Count} строк", LogLevel.Ok);
                }
                catch (Exception ex)
                {
                    log($"❌ Ошибка загрузки Google Sheets: {ex.Message}", LogLevel.Err);
                    return;
                }
                if (workRecs.Count == 0)
                {
                    log("❌ В таблице нет данных для работы.", LogLevel.Err);
                    return;
                }
            }

            using var visualQueue = RunJournal.SaveQueue(opts, workRecs, false);
            string siteUrl = opts.SiteUrl;
            log($"🌐 Открываю Chrome...", LogLevel.Info);
            cb.StatusTextChanged?.Invoke("🌐 Запуск браузера...");
            await Task.Run(() => selenium.Start(), ct);

            log("🔐 Авторизация...", LogLevel.Info);
            cb.StatusTextChanged?.Invoke("🔐 Авторизация...");
            try
            {
                if (opts.UseQuickUrl)
                {
                    if (string.IsNullOrWhiteSpace(opts.QuickUrl))
                        throw new InvalidOperationException("Не указана ссылка для быстрого входа.");
                    log("⚡ Быстрый вход по ссылке...", LogLevel.Info);
                    await Task.Run(() => selenium.QuickLogin(opts.QuickUrl), ct);
                    var cur = new Uri(selenium.Driver.Url);
                    siteUrl = $"{cur.Scheme}://{cur.Host}";
                    log($"✅ Вошёл! Сайт: {siteUrl}", LogLevel.Ok);
                }
                else
                {
                    if (string.IsNullOrEmpty(opts.Login)) throw new InvalidOperationException("Не указан Email.");
                    if (string.IsNullOrEmpty(opts.Password)) throw new InvalidOperationException("Не указан пароль.");
                    await Task.Run(() => selenium.Login(opts.Login, opts.Password, siteUrl), ct);
                    log("✅ Успешно вошёл!", LogLevel.Ok);
                }
            }
            catch (Exception ex)
            {
                log($"❌ Ошибка входа: {ex.Message}", LogLevel.Err);
                return;
            }

            int requestedWorkers = Math.Clamp(opts.SeleniumParallel, 1, 4);
            if (requestedWorkers > 1)
            {
                log($"🌐 Запускаю ещё {requestedWorkers - 1} независимых окон Chrome...", LogLevel.Info);
                for (int workerNo = 2; workerNo <= requestedWorkers; workerNo++)
                {
                    ct.ThrowIfCancellationRequested();
                    int workerLabel = workerNo;
                    var worker = new SeleniumService
                    {
                        Speed = speed,
                        Log = (m, l) => log($"   [окно {workerLabel}] {m}", l)
                    };
                    try
                    {
                        await Task.Run(worker.Start, ct);
                        if (opts.UseQuickUrl) await Task.Run(() => worker.QuickLogin(opts.QuickUrl), ct);
                        else await Task.Run(() => worker.Login(opts.Login, opts.Password, siteUrl), ct);
                        seleniumWorkers.Add(worker);
                        log($"✅ Окно {workerLabel} готово", LogLevel.Ok);
                    }
                    catch (Exception ex)
                    {
                        worker.Quit();
                        log($"⚠ Окно {workerLabel} не запустилось: {ex.Message}. Продолжаю оставшимися.", LogLevel.Warn);
                    }
                }
            }

            // Список существующих проектов (для skip_dup)
            var existing = new HashSet<string>();
            var operatorPrefixes = Array.ConvertAll(opts.Operators, o => o.Prefix);
            var expectedBaseNames = workRecs.SelectMany(rec => new[]
                {
                    string.IsNullOrEmpty(rec.Op) ? null : $"{rec.Op}_{rec.Site}_O",
                    string.IsNullOrEmpty(rec.Mg) ? null : $"{rec.Mg}_{rec.Site}_M"
                }).Where(x => x != null).Select(x => x!).ToArray();
            exactLookupNames = expectedBaseNames.SelectMany(name =>
                new[] { name }.Concat(operatorPrefixes.Select(op => op + "_" + name))).ToArray();
            if (opts.SkipDuplicates || opts.ResumeFrom != null)
            {
                log("🔍 Загружаю список существующих проектов...", LogLevel.Info);
                try
                {
                    existing = await Task.Run(() => selenium.FindExistingProjectNames(siteUrl, exactLookupNames, ct), ct);
                    if (opts.ResumeFrom != null)
                    {
                        await Task.Delay(3000, ct);
                        var unresolved = exactLookupNames.Where(n => !existing.Contains(n)).ToArray();
                        existing.UnionWith(await Task.Run(() => selenium.FindExistingProjectNames(siteUrl, unresolved, ct), ct));
                    }
                    log($"  Найдено существующих: {existing.Count}", LogLevel.Dim);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("Не удалось проверить дубли; запуск отменён: " + ex.Message, ex);
                }
            }

            int totalProjects = workRecs.Sum(r =>
                (string.IsNullOrEmpty(r.Op) ? 0 : 1) + (string.IsNullOrEmpty(r.Mg) ? 0 : 1));
            log(SEP, LogLevel.Dim);
            log($"🚀 СТАРТ · Selenium · {opts.Site} · скорость: {speed.Display}", LogLevel.Bold);
            log($"   {workRecs.Count} строк · ~{totalProjects} проектов · Тег: {opts.Tag} · Источник: {Constants.SourceDisplay(opts.SourceType)}", LogLevel.Info);
            log(SEP, LogLevel.Dim);
            cb.StatusTextChanged?.Invoke($"🚀 Работаю... 0/{totalProjects}");

            int doneCount = 0;

            void UpdateProgress()
            {
                cb.StatsChanged?.Invoke(statsCreated, statsSkipped, statsErrors);
                cb.ProgressChanged?.Invoke(doneCount, totalProjects);
                int es = (int)sw.Elapsed.TotalSeconds;
                cb.StatusTextChanged?.Invoke(
                    $"⏳ Создаю... {doneCount}/{totalProjects}  ⏱ {es / 60:00}:{es % 60:00}");
            }

            bool dispatchInterrupted = false;
            string[] Missing(string name) => SeleniumService.MissingOperators(existing, name, operatorPrefixes);
            var scheduled = new HashSet<string>(StringComparer.Ordinal);
            // ── Фаза 1 ───────────────────────────────────────────────────
            if (seleniumWorkers.Count > 1)
            {
                var queue = new System.Collections.Concurrent.ConcurrentQueue<(string Phone, string Type, PhoneRecord Rec)>();
                foreach (var rec in workRecs)
                {
                    if (!string.IsNullOrEmpty(rec.Op)) queue.Enqueue((rec.Op, "O", rec));
                    if (!string.IsNullOrEmpty(rec.Mg)) queue.Enqueue((rec.Mg, "M", rec));
                }
                var sync = new object();
                var retired = new HashSet<SeleniumService>();
                var tasks = seleniumWorkers.Select((worker, workerIndex) => Task.Run(() =>
                {
                    while (!ct.IsCancellationRequested)
                    {
                        _pauseGate.Wait(ct);
                        if (!queue.TryDequeue(out var job)) return;
                        var (phone, ptype, rec) = job;
                        var projName = $"{phone}_{rec.Site}_{ptype}";
                        cb.RowStatusChanged?.Invoke(rec, "active");
                        log($"━━ [окно {workerIndex + 1}] {projName}", LogLevel.Info);

                        lock (sync)
                        {
                            if (!scheduled.Add(projName) || Missing(projName).Length == 0)
                            {
                                statsSkipped++; doneCount++;
                                detailsSkipped.Add(projName + " (дубль)");
                                cellStatus[(rec.RowNum, ptype)] = "dup";
                                cb.RowStatusChanged?.Invoke(rec, "skip");
                                UpdateProgress();
                                continue;
                            }
                        }

                        try
                        {
                            worker.CreateProject(phone, ptype, opts.SourceType, opts.Tag, opts.RegionNames,
                                opts.Limit, opts.Days, rec.Site, siteUrl,
                                Missing(projName));
                            lock (sync)
                            {
                                statsCreated++; doneCount++;
                                detailsCreated.Add(projName);
                                cellStatus[(rec.RowNum, ptype)] = "ok";
                                cb.RowStatusChanged?.Invoke(rec, "ok");
                                log($"  ✅ [окно {workerIndex + 1}] {projName}", LogLevel.Ok);
                                UpdateProgress();
                            }
                        }
                        catch (InvalidOperationException ex) when (IsExistingPhoneRejected(ex.Message, phone))
                        {
                            lock (sync)
                            {
                                statsSkipped++; doneCount++;
                                detailsSkipped.Add(projName + " (номер уже есть в CRM)");
                                cellStatus[(rec.RowNum, ptype)] = "dup";
                                UpdateProgress();
                            }
                        }
                        catch (UnconfirmedSaveException)
                        {
                            lock (sync)
                            {
                                retired.Add(worker);
                                statsErrors++; doneCount++;
                                cellStatus[(rec.RowNum, ptype)] = "unknown";
                                detailsFailed.Add(projName + " (результат неизвестен)");
                                log($"⏳ Окно {workerIndex + 1} приостановлено. Проверю сохранение в CRM.", LogLevel.Warn);
                                UpdateProgress();
                            }
                            return;
                        }
                        catch (Exception ex) when (IsBrowserDead(ex))
                        {
                            lock (sync)
                            {
                                retired.Add(worker);
                                statsErrors++; doneCount++;
                                cellStatus[(rec.RowNum, ptype)] = "unknown";
                                detailsFailed.Add(projName + " (окно закрылось, результат неизвестен)");
                                log($"Окно {workerIndex + 1} закрылось. Остальные продолжают работу.", LogLevel.Warn);
                                UpdateProgress();
                            }
                            return;
                        }
                        catch (Exception ex)
                        {
                            lock (sync)
                            {
                                statsErrors++; doneCount++;
                                failedList.Add((phone, ptype, rec));
                                cellStatus[(rec.RowNum, ptype)] = "err";
                                log($"  ⚠ [окно {workerIndex + 1}] {projName}: {ex.Message} → в повтор", LogLevel.Warn);
                                cb.RowStatusChanged?.Invoke(rec, "err");
                                UpdateProgress();
                            }
                        }
                    }
                }, ct)).ToArray();
                await Task.WhenAll(tasks);

                var survivor = seleniumWorkers.FirstOrDefault(w => !retired.Contains(w));
                if (survivor != null) selenium = survivor;
                else
                {
                    dispatchInterrupted = true;
                    log("Все окна недоступны. Очередь остановлена.", LogLevel.Warn);
                    while (queue.TryDequeue(out var left))
                    {
                        cellStatus[(left.Rec.RowNum, left.Type)] = "skipped";
                        detailsFailed.Add($"{left.Phone}_{left.Rec.Site}_{left.Type} (не запускался после аварийной остановки)");
                        statsErrors++;
                    }
                    failedList.Clear();
                }

                foreach (var rec in workRecs)
                {
                    var states = new[] { "O", "M" }
                        .Where(t => !string.IsNullOrEmpty(t == "O" ? rec.Op : rec.Mg))
                        .Select(t => cellStatus.GetValueOrDefault((rec.RowNum, t)))
                        .ToArray();
                    cb.RowStatusChanged?.Invoke(rec,
                        states.Any(s => s is "err" or "unknown") ? "err" :
                        states.Any(s => s == "ok") ? "ok" : "skip");
                }
            }
            else for (int i = 0; i < workRecs.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                if (browserClosed) break;
                _pauseGate.Wait(ct);
                if (ct.IsCancellationRequested) break;

                var rec = workRecs[i];
                cb.RowStatusChanged?.Invoke(rec, "active");
                log($"━━ [{i + 1}/{workRecs.Count}] {rec.Site}", LogLevel.Info);

                var phones = new List<(string Phone, string Type)>();
                if (!string.IsNullOrEmpty(rec.Op)) phones.Add((rec.Op, "O"));
                if (!string.IsNullOrEmpty(rec.Mg)) phones.Add((rec.Mg, "M"));
                if (phones.Count == 0)
                {
                    log("  ⏭ Нет телефонов, пропускаю", LogLevel.Dim);
                    statsSkipped++;
                    cb.StatsChanged?.Invoke(statsCreated, statsSkipped, statsErrors);
                    cb.RowStatusChanged?.Invoke(rec, "skip");
                    continue;
                }

                bool anyOk = false, anyErr = false;
                foreach (var (phone, ptype) in phones)
                {
                    if (ct.IsCancellationRequested) break;
                    if (browserClosed) break;
                    _pauseGate.Wait(ct);
                    if (ct.IsCancellationRequested) break;

                    var projName = $"{phone}_{rec.Site}_{ptype}";
                    if (!scheduled.Add(projName) || Missing(projName).Length == 0)
                    {
                        log($"  ⏭ Дубль: {phone} | {rec.Site}", LogLevel.Dim);
                        statsSkipped++; doneCount++;
                        detailsSkipped.Add($"{projName} (дубль)");
                        cellStatus[(rec.RowNum, ptype)] = "dup";
                        UpdateProgress();
                        continue;
                    }

                    var swItem = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        await Task.Run(() => selenium.CreateProject(
                            phone, ptype, opts.SourceType, opts.Tag, opts.RegionNames,
                            opts.Limit, opts.Days, rec.Site, siteUrl,
                            Missing(projName)), ct);
                        swItem.Stop();
                        log($"  ✅ {projName}  ({swItem.Elapsed.TotalSeconds:F1} c)", LogLevel.Ok);
                        statsCreated++; doneCount++; anyOk = true;
                        detailsCreated.Add(projName);
                        cellStatus[(rec.RowNum, ptype)] = "ok";
                    }
                    catch (InvalidOperationException ex) when (IsExistingPhoneRejected(ex.Message, phone))
                    {
                        statsSkipped++; doneCount++;
                        detailsSkipped.Add(projName + " (номер уже есть в CRM)");
                        cellStatus[(rec.RowNum, ptype)] = "dup";
                        UpdateProgress();
                    }
                    catch (UnconfirmedSaveException ex)
                    {
                        log($"  ⚠ {projName}: {ex.Message}", LogLevel.Warn);
                        statsErrors++; doneCount++; anyErr = true;
                        cellStatus[(rec.RowNum, ptype)] = "unknown";
                        detailsFailed.Add($"{projName} (результат неизвестен, повтор отключён)");
                    }
                    catch (Exception ex) when (IsBrowserDead(ex))
                    {
                        log($"  🛑 {projName}: браузер закрыт пользователем — прерываю", LogLevel.Err);
                        statsErrors++; doneCount++; anyErr = true;
                        cellStatus[(rec.RowNum, ptype)] = "err";
                        detailsFailed.Add($"{projName} (браузер закрыт)");
                        browserClosed = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        var msg = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message;
                        log($"  ⚠ {projName}: {msg} → в повтор", LogLevel.Warn);
                        statsErrors++; doneCount++; anyErr = true;
                        failedList.Add((phone, ptype, rec));
                        cellStatus[(rec.RowNum, ptype)] = "err";
                        try
                        {
                            var cancel = selenium.Driver.FindElement(OpenQA.Selenium.By.XPath(
                                "//button[.//span[normalize-space(text())='Отмена']]"));
                            ((OpenQA.Selenium.IJavaScriptExecutor)selenium.Driver)
                                .ExecuteScript("arguments[0].click();", cancel);
                            await Task.Delay(1000, ct);
                        }
                        catch { }
                    }

                    UpdateProgress();
                    int gap = (int)Math.Round(1000 * speed.Factor);
                    if (gap > 0) { try { await Task.Delay(gap, ct); } catch (TaskCanceledException) { } }
                }

                cb.RowStatusChanged?.Invoke(rec, anyErr ? "err" : anyOk ? "ok" : "skip");
            }

            if (browserClosed)
            {
                log("🛑 Дальнейшее создание прервано — браузер закрыт.", LogLevel.Warn);
            }

            // ── Фаза 2: Retry упавших ────────────────────────────────────
            if (failedList.Count > 0 && !ct.IsCancellationRequested && !browserClosed)
            {
                log(SEP, LogLevel.Dim);
                log($"🔄 Повтор {failedList.Count} ошибочных...", LogLevel.Bold);
                cb.StatusTextChanged?.Invoke($"🔄 Повтор {failedList.Count}...");
                await Task.Delay(3000, ct);

                // Перед повтором проверяем только спорные строки, включая каждого оператора.
                var retryNames = failedList.Select(j => $"{j.Phone}_{j.Rec.Site}_{j.Type}")
                    .SelectMany(name => new[] { name }.Concat(operatorPrefixes.Select(op => op + "_" + name))).ToArray();
                var retryExisting = await Task.Run(() => selenium.FindExistingProjectNames(siteUrl, retryNames, ct), ct);
                var stillFailed = new List<(string Phone, string Type, PhoneRecord Rec)>();
                for (int idx = 0; idx < failedList.Count; idx++)
                {
                    if (ct.IsCancellationRequested) break;
                    if (browserClosed) break;
                    _pauseGate.Wait(ct);
                    var (phone, ptype, rec) = failedList[idx];
                    string retryName = $"{phone}_{rec.Site}_{ptype}";
                    if (SeleniumService.ProjectExists(retryExisting, retryName, operatorPrefixes))
                    {
                        statsSkipped++;
                        statsErrors = Math.Max(0, statsErrors - 1);
                        cellStatus[(rec.RowNum, ptype)] = "dup";
                        detailsSkipped.Add(retryName + " (уже есть в CRM)");
                        continue;
                    }
                    var retryOps = operatorPrefixes.Where(op => !retryExisting.Contains(op + "_" + retryName)).ToArray();
                    log($"  🔄 [{idx + 1}/{failedList.Count}] Повтор: {retryName}", LogLevel.Info);
                    try
                    {
                        await Task.Run(() => selenium.CreateProject(
                            phone, ptype, opts.SourceType, opts.Tag, opts.RegionNames,
                            opts.Limit, opts.Days, rec.Site, siteUrl,
                            retryOps), ct);
                        log($"  ✅ Повтор успешен", LogLevel.Ok);
                        statsCreated++;
                        statsErrors = Math.Max(0, statsErrors - 1);
                        detailsCreated.Add($"{phone}_{rec.Site}_{ptype} (повтор)");
                        cellStatus[(rec.RowNum, ptype)] = "ok";
                    }
                    catch (InvalidOperationException ex) when (IsExistingPhoneRejected(ex.Message, phone))
                    {
                        statsSkipped++;
                        statsErrors = Math.Max(0, statsErrors - 1);
                        cellStatus[(rec.RowNum, ptype)] = "dup";
                        detailsSkipped.Add($"{phone}_{rec.Site}_{ptype} (номер уже есть в CRM)");
                    }
                    catch (UnconfirmedSaveException ex2)
                    {
                        log($"  ⚠ {ex2.Message}", LogLevel.Warn);
                        cellStatus[(rec.RowNum, ptype)] = "unknown";
                        detailsFailed.Add($"{phone}_{rec.Site}_{ptype} (результат неизвестен)");
                    }
                    catch (Exception ex2) when (IsBrowserDead(ex2))
                    {
                        log($"  🛑 Повтор: браузер закрыт — прерываю", LogLevel.Err);
                        stillFailed.Add((phone, ptype, rec));
                        detailsFailed.Add($"{phone}_{rec.Site}_{ptype} (браузер закрыт)");
                        browserClosed = true;
                        break;
                    }
                    catch (Exception ex2)
                    {
                        var msg = ex2.Message.Length > 200 ? ex2.Message[..200] : ex2.Message;
                        log($"  ❌ Повтор провален: {msg}", LogLevel.Err);
                        stillFailed.Add((phone, ptype, rec));
                        detailsFailed.Add($"{phone}_{rec.Site}_{ptype}");
                        try
                        {
                            var cancel = selenium.Driver.FindElement(OpenQA.Selenium.By.XPath(
                                "//button[.//span[normalize-space(text())='Отмена']]"));
                            ((OpenQA.Selenium.IJavaScriptExecutor)selenium.Driver)
                                .ExecuteScript("arguments[0].click();", cancel);
                            await Task.Delay(1000, ct);
                        }
                        catch { }
                    }
                    cb.StatsChanged?.Invoke(statsCreated, statsSkipped, statsErrors);
                    try { await Task.Delay(1000, ct); } catch (TaskCanceledException) { }
                }
                failedList = stillFailed;
            }

            // ── Фаза 3: безопасная добивка неопределённых ────────────────
            // Не повторяем запрос вслепую: сначала дважды спрашиваем CRM по
            // точному имени. Только подтверждённо отсутствующие создаём снова.
            var uncertainJobs = workRecs.SelectMany(rec => new[]
                {
                    (Phone: rec.Op, Type: "O", Rec: rec),
                    (Phone: rec.Mg, Type: "M", Rec: rec)
                })
                .Where(j => !string.IsNullOrEmpty(j.Phone) &&
                            cellStatus.GetValueOrDefault((j.Rec.RowNum, j.Type)) == "unknown")
                .ToList();
            if (!dispatchInterrupted && uncertainJobs.Count > 0 && !ct.IsCancellationRequested && !browserClosed)
            {
                log(SEP, LogLevel.Dim);
                log($"🔎 Проверяю {uncertainJobs.Count} неопределённых перед безопасной добивкой...", LogLevel.Bold);
                var uncertainNames = uncertainJobs.Select(j => $"{j.Phone}_{j.Rec.Site}_{j.Type}")
                    .SelectMany(name => new[] { name }.Concat(operatorPrefixes.Select(op => op + "_" + name))).ToArray();
                var confirmed = await Task.Run(() => selenium.FindExistingProjectNames(siteUrl, uncertainNames, ct), ct);
                var absent = uncertainJobs.Where(j => !SeleniumService.ProjectExists(confirmed,
                    $"{j.Phone}_{j.Rec.Site}_{j.Type}", operatorPrefixes)).ToList();
                if (absent.Count > 0)
                {
                    await Task.Delay(3000, ct);
                    confirmed.UnionWith(await Task.Run(() => selenium.FindExistingProjectNames(siteUrl, uncertainNames, ct), ct));
                    absent = absent.Where(j => !SeleniumService.ProjectExists(confirmed,
                        $"{j.Phone}_{j.Rec.Site}_{j.Type}", operatorPrefixes)).ToList();
                }

                foreach (var j in uncertainJobs.Except(absent))
                {
                    var name = $"{j.Phone}_{j.Rec.Site}_{j.Type}";
                    cellStatus[(j.Rec.RowNum, j.Type)] = "ok";
                    statsCreated++; statsErrors = Math.Max(0, statsErrors - 1);
                    detailsFailed.RemoveAll(x => x.StartsWith(name, StringComparison.Ordinal));
                    if (!detailsCreated.Contains(name)) detailsCreated.Add(name);
                    log($"  ✅ {name}: уже создан, повтор не нужен", LogLevel.Ok);
                }

                if (absent.Count > 0) log($"🔄 Доздаю действительно отсутствующие: {absent.Count}", LogLevel.Bold);
                foreach (var j in absent)
                {
                    ct.ThrowIfCancellationRequested();
                    _pauseGate.Wait(ct);
                    var name = $"{j.Phone}_{j.Rec.Site}_{j.Type}";
                    var missingOperators = operatorPrefixes.Where(op => !confirmed.Contains(op + "_" + name)).ToArray();
                    if (missingOperators.Length == 0) continue;
                    try
                    {
                        await Task.Run(() => selenium.CreateProject(j.Phone, j.Type, opts.SourceType, opts.Tag,
                            opts.RegionNames, opts.Limit, opts.Days, j.Rec.Site, siteUrl, missingOperators), ct);
                        cellStatus[(j.Rec.RowNum, j.Type)] = "ok";
                        statsCreated++; statsErrors = Math.Max(0, statsErrors - 1);
                        detailsFailed.RemoveAll(x => x.StartsWith(name, StringComparison.Ordinal));
                        detailsCreated.Add(name + " (безопасная добивка)");
                        log($"  ✅ {name}: доздан", LogLevel.Ok);
                    }
                    catch (UnconfirmedSaveException ex)
                    {
                        log($"  ⏳ {name}: {ex.Message}", LogLevel.Warn);
                    }
                    catch (Exception ex)
                    {
                        cellStatus[(j.Rec.RowNum, j.Type)] = "err";
                        log($"  ❌ {name}: добивка не удалась: {ex.Message}", LogLevel.Err);
                    }
                }
            }

            siteUrlForFinalize = siteUrl;

            // ── Итог + раскраска Google Таблицы ─────────────────────────
            sw.Stop();
            var elapsed = (int)sw.Elapsed.TotalSeconds;
            bool interrupted = ct.IsCancellationRequested || dispatchInterrupted || browserClosed;
            await ColorSheetAndSaveHistoryAsync(elapsed, interrupted);
            string outcome = interrupted ? "⏸ Прогон прерван" : statsErrors > 0 ? "Завершено с замечаниями" : "✅ Готово";
            cb.StatsChanged?.Invoke(statsCreated, statsSkipped, statsErrors);
            log(SEP, LogLevel.Dim);
            log($"{outcome}  ✅ {statsCreated}   ⏭ {statsSkipped}   ❌ {statsErrors}   ⏱ {elapsed / 60:00}:{elapsed % 60:00}",
                LogLevel.Bold);
            if (failedList.Count > 0)
            {
                log($"❌ Не удалось создать {failedList.Count}:", LogLevel.Err);
                foreach (var (p, t, r) in failedList.Take(20))
                    log($"  ❌ {p} | {r.Site} | тип:{t}", LogLevel.Err);
                if (failedList.Count > 20)
                    log($"  ... и ещё {failedList.Count - 20}", LogLevel.Err);
            }
            log(SEP, LogLevel.Dim);

            int uncertain = cellStatus.Values.Count(s => s == "unknown");
            if (uncertain > 0)
                log($"⚠ Без подтверждения: {uncertain}. Автоповтор отключён, ячейки оставлены без изменения.", LogLevel.Warn);
            cb.StatusTextChanged?.Invoke($"{outcome}. Создано {statsCreated}  ⏱ {elapsed / 60:00}:{elapsed % 60:00}");
            cb.ProgressChanged?.Invoke(Math.Max(0, doneCount - uncertain), totalProjects);

            if ((interrupted || statsErrors > 0) && visualQueue != null)
                log("↩ Очередь сохранена. При следующем запуске выберите продолжение.", LogLevel.Info);
            if (interrupted) return;
            if (statsErrors == 0 && doneCount >= totalProjects) visualQueue?.Finish();
            if (statsErrors > 0) App.Sound.PlayError();
            else App.Sound.PlayDone();
        }
        catch (OperationCanceledException)
        {
            log("⏹ Остановлено пользователем", LogLevel.Warn);
            cb.StatusTextChanged?.Invoke("⏹ Остановлено");
            sw.Stop();
            try { await ColorSheetAndSaveHistoryAsync((int)sw.Elapsed.TotalSeconds, true); } catch { }
        }
        catch (Exception ex)
        {
            log($"💥 Критическая ошибка: {ex.GetType().Name}: {ex.Message}", LogLevel.Err);
            sw.Stop();
            try { await ColorSheetAndSaveHistoryAsync((int)sw.Elapsed.TotalSeconds, true); } catch { }
        }
        finally
        {
            foreach (var worker in seleniumWorkers) try { worker.Quit(); } catch { }
            IsRunning = false;
            IsPaused = false;
            _cts?.Dispose();
            _cts = null;
        }

        // ── Локальный финализатор: верифицирует с сервером (если можем),
        //    раскрашивает ячейки и сохраняет историю. Запускается ровно 1 раз. ──
        async Task ColorSheetAndSaveHistoryAsync(int elapsedSec, bool wasInterrupted)
        {
            if (finalizeRan) return;
            finalizeRan = true;

            // Раскраска нужна только если мы загружали из Google Таблицы
            // и было хоть что-то обработано
            if (cellStatus.Count > 0 && workRecs.Count > 0 &&
                ((!opts.UseManualTable && App.Sheets.CurrentSpreadsheetId != null) || cellStatus.ContainsValue("unknown")))
            {
                bool verified = false;
                if (!browserClosed)
                {
                    try
                    {
                        log("🔍 Сверяю результат с сервером перед раскраской...", LogLevel.Info);
                        var serverNames = await Task.Run(() => selenium.FindExistingProjectNames(siteUrlForFinalize, exactLookupNames));
                        log($"   Подтверждено точным поиском: {serverNames.Count}", LogLevel.Dim);
                        // Согласовываем cellStatus с тем что реально есть на сервере
                        foreach (var rec in workRecs)
                        {
                            foreach (var ptype in new[] { "O", "M" })
                            {
                                var phone = ptype == "O" ? rec.Op : rec.Mg;
                                if (string.IsNullOrEmpty(phone)) continue;
                                var name = $"{phone}_{rec.Site}_{ptype}";
                                bool onServer = SeleniumService.ProjectExists(serverNames, name, Array.ConvertAll(opts.Operators, o => o.Prefix));
                                cellStatus.TryGetValue((rec.RowNum, ptype), out var cur);
                                if (cur == null || cur == "dup") continue;
                                if (onServer && cur == "unknown")
                                {
                                    cellStatus[(rec.RowNum, ptype)] = "ok";
                                    statsCreated++;
                                    statsErrors = Math.Max(0, statsErrors - 1);
                                    detailsFailed.RemoveAll(x => x.StartsWith(name, StringComparison.Ordinal));
                                    if (!detailsCreated.Contains(name)) detailsCreated.Add(name);
                                    log($"✅ {name}: создание подтверждено точным поиском CRM.", LogLevel.Ok);
                                }
                                else if (!onServer && cur == "ok")
                                {
                                    // Успешный rt-project-save с status=OK и ID сильнее
                                    // списка: CRM применяет проекты асинхронно, особенно после 21:00.
                                    log($"   ↪ {name}: CRM уже подтвердила сохранение ответом OK; ожидается появление в списке.", LogLevel.Dim);
                                }
                            }
                        }
                        verified = true;
                    }
                    catch (Exception ex)
                    {
                        log($"⚠ Сверка не удалась: {ex.Message}", LogLevel.Warn);
                    }
                }

                if (!opts.UseManualTable && App.Sheets.CurrentSpreadsheetId != null)
                {
                    if (!verified)
                        log("⚠ Раскрашиваю БЕЗ сверки с сервером — проверьте Google Таблицу вручную!", LogLevel.Warn);
                    else
                        log("🎨 Раскрашиваю Google Таблицу...", LogLevel.Info);

                    // Собираем ВСЕ ячейки и красим одним batch-запросом с ожиданием.
                    // Раньше тут было `_ = ColorCellAsync(...)` на каждую ячейку — запросы
                    // улетали без await, и при закрытии приложения часть просто не долетала.
                    var paint = new List<GoogleSheetsService.CellPaint>();
                    foreach (var rec in workRecs)
                    {
                        cellStatus.TryGetValue((rec.RowNum, "O"), out var opSt);
                        cellStatus.TryGetValue((rec.RowNum, "M"), out var mgSt);

                        string OpColor(string? s) => s switch
                        {
                            "ok"  => "yellow",
                            "err" => "red",
                            "dup" => "",
                            _     => "",
                        };

                        if (!string.IsNullOrEmpty(rec.Op) && !string.IsNullOrEmpty(opSt))
                        {
                            var c = OpColor(opSt);
                            if (c != "") paint.Add(new GoogleSheetsService.CellPaint(rec.RowNum, 2, c));
                        }

                        if (!string.IsNullOrEmpty(rec.Mg) && !string.IsNullOrEmpty(mgSt))
                        {
                            var c = OpColor(mgSt);
                            if (rec.Mg == rec.Op && !string.IsNullOrEmpty(rec.Op) && c != "") c = "pink";
                            if (c != "") paint.Add(new GoogleSheetsService.CellPaint(rec.RowNum, 3, c));
                        }
                    }

                    int colored = await App.Sheets.ColorCellsAsync(paint, s => log("   ⚠ " + s, LogLevel.Warn));
                    if (colored == paint.Count)
                        log($"   Закрашено {colored} ячеек", LogLevel.Dim);
                    else
                        log($"   ⚠ Закрашено {colored} из {paint.Count} — остальное не прошло, проверь таблицу.",
                            LogLevel.Warn);
                }
            }

            // Сохраняем историю один раз
            int errorsCount = statsErrors;
            App.History.Add(new SessionHistory
            {
                Date           = DateTime.Now.ToString("dd.MM.yyyy HH:mm"),
                Site           = opts.Site,
                Mode           = wasInterrupted ? "🌐 Selenium (прервано)" : "🌐 Selenium",
                Created        = statsCreated,
                Skipped        = statsSkipped,
                Errors         = errorsCount,
                ElapsedSeconds = elapsedSec,
                Details        = BuildDetailsReport(opts, statsCreated, statsSkipped, errorsCount,
                                                    statsCreated, statsSkipped,
                                                    detailsCreated, detailsSkipped, detailsFailed,
                                                    elapsedSec),
            });
        }
    }

    public void Pause()
    {
        if (!IsRunning) return;
        IsPaused = true;
        _pauseGate.Reset();
    }

    public void Resume()
    {
        if (!IsRunning) return;
        IsPaused = false;
        _pauseGate.Set();
    }

    public void Stop()
    {
        _cts?.Cancel();
        _pauseGate.Set(); // разбудить если на паузе
    }

    /// <summary>
    /// Главная точка входа — API-режим. Параллельный, с полной обвязкой на живучесть.
    ///
    /// Фазы:
    ///   0. Загрузка таблицы, снимок существующих проектов, построение плоского списка заданий,
    ///      отсев дублей, предложение продолжить прерванный прогон.
    ///   1. Параллельное создание (N потоков) с повторами и предохранителем.
    ///   2. Сверка с сервером: разбираем «непонятные» (таймаут) — создалось или нет.
    ///   3. Добивка того, что реально не создалось, и повторная сверка.
    ///   4. Финал: подсветка строк, раскраска таблицы одним batch-запросом, история.
    ///      Фаза 4 выполняется ВСЕГДА — и при Стопе, и при падении сервиса, и при исключении.
    /// </summary>
    public async Task RunApiAsync(BotRunOptions opts, BotRunCallbacks cb)
    {
        if (IsRunning) throw new InvalidOperationException("Бот уже запущен.");

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsRunning = true;
        IsPaused = false;
        _pauseGate.Set();

        var sw = Stopwatch.StartNew();
        const string SEP = "──────────────────────────────────────────────────";
        var log = cb.Log ?? ((_, _) => { });
        var res = (opts.Resilience ?? new ResilienceOptions()).Sanitized();

        // ── Состояние, которое нужно финализатору ────────────────────────
        var workRecs       = new List<PhoneRecord>();
        var jobs           = new List<ApiJob>();
        var dupPhones      = new HashSet<(string Phone, string Ptype, int Row)>();
        var detailsSkipped = new List<string>();
        RunJournal? journal  = null;
        ApiThrottle? throttle = null;
        SeleniumService? verifyBrowser = null;
        bool finalizeRan  = false;
        bool completed    = false;
        int  statsSkipped = 0;
        string endNote    = "";

        async Task<ExistingProjectsSnapshot> VerifyExactlyInBrowserAsync(
            IEnumerable<string> names, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(opts.SiteUrl))
                throw new InvalidOperationException("не задан адрес CRM для резервной сверки");
            if (!opts.UseQuickUrl && (string.IsNullOrWhiteSpace(opts.Login) || string.IsNullOrWhiteSpace(opts.Password)))
                throw new InvalidOperationException("для резервной сверки нужны логин и пароль CRM");

            var requested = names.Where(n => !string.IsNullOrWhiteSpace(n))
                                 .Distinct(StringComparer.Ordinal).ToArray();
            var found = await ApiRecovery.ReadAsync(async () =>
            {
                await EnsureVerifyBrowserAsync(token);
                return await Task.Run(() => verifyBrowser!.FindExistingProjectNames(opts.SiteUrl, requested, token), token);
            }, ex => ex is TimeoutException or OpenQA.Selenium.WebDriverException,
            (delay, ex) =>
            {
                log($"⏳ CRM не ответила на сверку. Повторю проверку через {delay} с.", LogLevel.Warn);
                // Обычные HTTP-сбои не требуют нового входа и запуска Chrome.
                if (verifyBrowser != null && ex is OpenQA.Selenium.WebDriverException)
                {
                    verifyBrowser.Quit();
                    verifyBrowser = null;
                }
            }, token);
            var result = new ExistingProjectsSnapshot();
            foreach (var name in found)
            {
                result.FullNames.Add(name);
                // BaseNames означает реальный проект без операторского префикса.
                // Раньше мы снимали B1_/B2_/B3_ с любого найденного имени, из-за
                // чего наличие только B1 ошибочно помечало B2 и B3 как дубли.
                if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^B\d+_"))
                    result.BaseNames.Add(name);
            }
            return result;
        }

        async Task EnsureVerifyBrowserAsync(CancellationToken token)
        {
            if (verifyBrowser != null) return;

            log("🌐 Открываю служебное подключение к CRM...", LogLevel.Warn);
            verifyBrowser = new SeleniumService
            {
                Speed = SeleniumSpeed.Safe,
                Headless = true,
                Log = (m, l) => log("   [CRM] " + m, l)
            };
            try
            {
                await Task.Run(verifyBrowser.Start, token);
                if (opts.UseQuickUrl)
                    await Task.Run(() => verifyBrowser.QuickLogin(opts.QuickUrl), token);
                else
                    await Task.Run(() => verifyBrowser.Login(opts.Login, opts.Password, opts.SiteUrl), token);
            }
            catch
            {
                verifyBrowser.Quit();
                verifyBrowser = null;
                throw;
            }
        }

        try
        {
            // ── Базовая валидация ────────────────────────────────────────
            if (string.IsNullOrWhiteSpace(opts.ApiToken))
            {
                log("❌ Не указан API токен.", LogLevel.Err);
                return;
            }

            // ── Загрузка таблицы (если не ручной режим) ──────────────────
            if (opts.UseManualTable)
            {
                workRecs = ApplyRange(opts.Records.Where(r => r.HasData), opts).ToList();
                if (workRecs.Count == 0)
                {
                    log("❌ Таблица пуста. В ручном режиме нужно заполнить данные на вкладке ТАБЛИЦА.", LogLevel.Err);
                    return;
                }
                log($"📋 Ручной режим: {workRecs.Count} строк", LogLevel.Info);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(opts.SheetUrl))
                {
                    log("❌ Не указана ссылка на Google Таблицу. Вставь её на левой панели → Источник данных.", LogLevel.Err);
                    return;
                }
                log("📊 Загружаю данные из Google Sheets...", LogLevel.Info);
                cb.StatusTextChanged?.Invoke("📊 Загрузка таблицы...");
                try
                {
                    using var sheetsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sheetsCts.CancelAfter(TimeSpan.FromSeconds(60));
                    var loaded = await App.Sheets.LoadPhonesAsync(opts.SheetUrl,
                        s => log("  → " + s, LogLevel.Dim), sheetsCts.Token);
                    var allRecords = loaded.Where(r => r.HasData).ToList();
                    cb.RowsLoaded?.Invoke(allRecords);
                    workRecs = ApplyRange(allRecords, opts).ToList();
                    var rangeText = opts.RangeTo.HasValue
                        ? $" (диапазон {opts.RangeFrom}–{opts.RangeTo.Value})"
                        : opts.RangeFrom > 1 ? $" (начиная со строки {opts.RangeFrom})" : "";
                    log($"✅ Загружено: {workRecs.Count} строк с данными{rangeText}", LogLevel.Ok);
                }
                catch (Exception ex)
                {
                    log($"❌ Ошибка загрузки Google Sheets: {ex.Message}", LogLevel.Err);
                    return;
                }
                if (workRecs.Count == 0)
                {
                    log("❌ В таблице нет данных для работы.", LogLevel.Err);
                    return;
                }
            }

            journal = RunJournal.SaveQueue(opts, workRecs, true);
            // ── Автоопределение кабинета + точечная проверка дублей ──────
            // Не вызываем gck_projects: на больших кабинетах он собирает весь
            // массив и падает по памяти/502. CRM уже умеет искать точные имена.
            var effectiveOperators = opts.Operators;
            int apiUserId;
            try
            {
                string[] availablePrefixes;
                if (TryGetCachedCabinet(opts, out apiUserId, out availablePrefixes))
                {
                    cb.StatusTextChanged?.Invoke("⚡ Кабинет загружен из кэша");
                    log($"⚡ Кабинет из безопасного кэша: user_id {apiUserId}; " +
                        $"операторы {string.Join(", ", availablePrefixes)}", LogLevel.Ok);
                }
                else
                {
                    cb.StatusTextChanged?.Invoke("🔎 Определяю кабинет...");
                    await EnsureVerifyBrowserAsync(ct);
                    apiUserId = await Task.Run(() => verifyBrowser!.GetApiUserId(opts.SiteUrl), ct);
                    availablePrefixes = await Task.Run(
                        () => verifyBrowser!.GetAvailableOperatorPrefixes(opts.SiteUrl, opts.SourceType), ct);
                    SaveCabinetCache(opts, apiUserId, availablePrefixes);
                    log($"✅ Кабинет определён и сохранён: user_id {apiUserId}; " +
                        $"доступны {string.Join(", ", availablePrefixes)}", LogLevel.Ok);
                }
                if (availablePrefixes.Length == 0)
                    throw new InvalidOperationException("В форме CRM нет доступных операторов для выбранного источника.");

                var available = availablePrefixes.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var selectedAvailable = opts.Operators.Where(o => available.Contains(o.Prefix)).ToArray();
                if (selectedAvailable.Length == 0)
                {
                    throw new InvalidOperationException("Выбранные операторы недоступны. В этом кабинете есть " +
                        string.Join(", ", availablePrefixes) + ". Проверьте выбор операторов.");
                }
                effectiveOperators = selectedAvailable;

                var ignored = opts.Operators.Select(o => o.Prefix)
                    .Where(p => !available.Contains(p)).ToArray();
                log($"   Использую: {string.Join(", ", effectiveOperators.Select(o => o.Prefix))}", LogLevel.Ok);
                if (ignored.Length > 0 && opts.ResumeFrom != null)
                    throw new InvalidOperationException("Состав операторов изменился. Очередь сохранена.");
                if (ignored.Length > 0)
                    log($"   ℹ Недоступные в этом кабинете операторы пропущены: {string.Join(", ", ignored)}", LogLevel.Warn);
            }
            catch (Exception ex)
            {
                log($"❌ Не удалось определить тип кабинета: {ex.Message}", LogLevel.Err);
                return;
            }

            ExistingProjectsSnapshot snapshot;
            // После обрыва часть запросов могла дойти до CRM, но не попасть в журнал.
            bool checkDuplicates = opts.SkipDuplicates || opts.ResumeFrom != null;
            if (checkDuplicates)
            {
                try
                {
                    var exactNames = workRecs.SelectMany(rec =>
                    {
                        var baseNames = new List<string>();
                        if (!string.IsNullOrEmpty(rec.Op)) baseNames.Add($"{rec.Op}_{rec.Site}_O");
                        if (!string.IsNullOrEmpty(rec.Mg) && rec.Mg != rec.Op) baseNames.Add($"{rec.Mg}_{rec.Site}_M");
                        return baseNames.SelectMany(n => new[] { n }.Concat(
                            effectiveOperators.Select(o => $"{o.Prefix}_{n}")));
                    });
                    snapshot = await VerifyExactlyInBrowserAsync(exactNames, ct);
                    if (opts.ResumeFrom != null)
                    {
                        await Task.Delay(3000, ct);
                        var second = await VerifyExactlyInBrowserAsync(exactNames.Where(n => !snapshot.FullNames.Contains(n)), ct);
                        snapshot.FullNames.UnionWith(second.FullNames);
                        snapshot.BaseNames.UnionWith(second.BaseNames);
                    }
                    log($"✅ Точечная проверка дублей: найдено {snapshot.FullNames.Count}", LogLevel.Ok);
                }
                catch (Exception ex)
                {
                    log($"❌ Точечная проверка дублей не удалась: {ex.Message}", LogLevel.Err);
                    return;
                }
            }
            else snapshot = new ExistingProjectsSnapshot();

            // ── Построение плоского списка заданий + отсев дублей ────────
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rec in workRecs)
            {
                var phones = new List<(string Phone, string Type)>();
                if (!string.IsNullOrEmpty(rec.Op)) phones.Add((rec.Op, "O"));
                if (!string.IsNullOrEmpty(rec.Mg) && !(rec.Mg == rec.Op && !string.IsNullOrEmpty(rec.Op)))
                    phones.Add((rec.Mg, "M"));

                foreach (var (phone, ptype) in phones)
                {
                    var baseName = $"{phone}_{rec.Site}_{ptype}";

                    // Дубль по телефону целиком — пропускаем все операторы разом
                    if (checkDuplicates && snapshot.BaseNames.Contains(baseName))
                    {
                        dupPhones.Add((phone, ptype, rec.RowNum));
                        statsSkipped += effectiveOperators.Length;
                        foreach (var op in effectiveOperators)
                            detailsSkipped.Add($"{op.Prefix}_{baseName} (дубль)");
                        continue;
                    }

                    foreach (var (opPrefix, opSrc) in effectiveOperators)
                    {
                        var fullName = $"{opPrefix}_{baseName}";

                        if (checkDuplicates &&
                            (snapshot.FullNames.Contains(fullName) || snapshot.NameSrc.Contains((baseName, opSrc))))
                        {
                            statsSkipped++;
                            dupPhones.Add((phone, ptype, rec.RowNum));
                            detailsSkipped.Add($"{fullName} (уже существует)");
                            continue;
                        }

                        // Один и тот же телефон дважды в таблице — второй раз не создаём
                        if (!seenNames.Add(fullName))
                        {
                            statsSkipped++;
                            detailsSkipped.Add($"{fullName} (повтор в таблице)");
                            continue;
                        }

                        jobs.Add(new ApiJob
                        {
                            Rec = rec, RowNum = rec.RowNum, Phone = phone, Ptype = ptype,
                            OpPrefix = opPrefix, OpSrc = opSrc, BaseName = baseName,
                        });
                    }
                }
            }

            // Журнал может относиться к другому кабинету или устареть после удаления.
            // Продолжаем по фактическому состоянию CRM, а не только по строкам "ok" на диске.
            if (opts.ResumeFrom != null)
                log($"↩ Продолжаю по данным CRM. Уже существует проектов: {statsSkipped}.", LogLevel.Info);

            var pending = jobs.Where(j => j.State == "").ToList();

            if (pending.Count == 0)
            {

                log("✅ Создавать нечего — всё уже существует или сделано в прошлом прогоне.", LogLevel.Ok);
                completed = true;
                return;
            }

            var opsSummary = string.Join(" ", effectiveOperators.Select(o => o.Prefix));
            int perOpLimit = Math.Max(1, opts.Limit / Math.Max(1, effectiveOperators.Length));

            var workdays = string.Concat(Constants.AllDays
                .Select((d, i) => opts.Days.Contains(d) ? (i + 1).ToString() : ""));
            if (workdays.Length == 0) workdays = "1234567";

            log(SEP, LogLevel.Dim);
            log($"🚀 СТАРТ · API режим · операторы: {opsSummary}", LogLevel.Bold);
            log($"   {workRecs.Count} строк · {pending.Count} проектов к созданию · пропущено дублей: {statsSkipped}", LogLevel.Info);
            log($"   Тег: {opts.Tag} · Лимит: {opts.Limit} ({perOpLimit}/оп.) · {Constants.SourceDisplay(opts.SourceType)}", LogLevel.Dim);
            log($"   ⚡ Предел параллельных запросов: {res.MaxParallel} · попыток: {res.MaxAttempts} · таймаут: {res.AttemptTimeoutSec} c", LogLevel.Dim);
            log(SEP, LogLevel.Dim);

            ProjectCreateRequest Build(ApiJob j) => new()
            {
                UserId   = apiUserId,
                Type     = opts.SourceType == "sites" ? "hosts" : "calls",
                Src      = j.OpSrc,
                Name     = j.BaseName,
                Limit    = perOpLimit,
                Content  = j.Phone,
                Status   = 1,
                Tag      = opts.Tag ?? "",
                Workdays = workdays,
                IsCrm    = 0,
                Regions  = opts.RegionCodes.Length > 0 ? opts.RegionCodes : null,
            };

            throttle = new ApiThrottle(res,
                probeCt => _api.PingAsync(opts.ApiToken, 15, probeCt),
                log,
                s => cb.StatusTextChanged?.Invoke(s));

            // ── Счётчики (несколько потоков → только Interlocked) ────────
            int doneCount = 0, cntOk = 0, cntErr = 0;
            int total = pending.Count;
            void OnJobDone(ApiJob j)
            {
                journal?.Record(j.FullName, j.RowNum, j.State, j.Error);

                if (j.State == "ok")            Interlocked.Increment(ref cntOk);
                else if (j.State is "err" or "unknown" or "skipped") Interlocked.Increment(ref cntErr);

                int done = Interlocked.Increment(ref doneCount);
                int ok = Volatile.Read(ref cntOk), err = Volatile.Read(ref cntErr);

                cb.StatsChanged?.Invoke(ok, statsSkipped, 0);
                cb.ProgressChanged?.Invoke(ok, total);
                cb.RowStatusChanged?.Invoke(j.Rec, "active");

                if (done % 25 == 0 || done == total)
                {
                    int es = (int)sw.Elapsed.TotalSeconds;
                    log($"   … {done}/{total} · ✅ {ok} · к проверке {err} · ⏱ {es / 60:00}:{es % 60:00}", LogLevel.Dim);
                }

                int e2 = (int)sw.Elapsed.TotalSeconds;
                if (!throttle.IsOpen)
                    cb.StatusTextChanged?.Invoke($"Создаю {done}/{total} · до {throttle.CurrentLimit} одновременно · на проверке {err} · {e2 / 60:00}:{e2 % 60:00}");
            }

            // ── Фаза 1: параллельное создание ────────────────────────────
            var batch = new ApiBatchRunner(_api, res, log);
            try
            {
                await batch.RunAsync(opts.ApiToken, pending, Build, throttle, _pauseGate, OnJobDone, ct);
            }
            catch (FatalApiException)
            {
                await ReconcileAsync("🔍 Проверяю отправленные до отказа карточки...", unknownOnly: true);
                throw;
            }

            if (throttle.GaveUp)
                endNote = "сервис не восстановился";

            bool verified = await ApiRecovery.RunAsync(jobs, res.MaxAttempts, throttle, ReconcileAsync,
                async retry =>
                {
                    log($"🔄 Повторяю отправку отсутствующих в CRM проектов: {retry.Count}.", LogLevel.Info);
                    cb.StatusTextChanged?.Invoke($"🔄 Повтор {retry.Count}...");
                    try
                    {
                        await batch.RunAsync(opts.ApiToken, retry, Build, throttle, _pauseGate,
                            j => journal?.Record(j.FullName, j.RowNum, j.State, j.Error), ct);
                    }
                    catch (FatalApiException)
                    {
                        await ReconcileAsync("🔍 Проверяю отправленные до отказа карточки...", unknownOnly: true);
                        throw;
                    }
                }, ct);

            // prostats.info отбрасывает часть корректно выглядящих городских и
            // мобильных номеров («Нет корректных номеров» / «Введите номера»),
            // хотя форма CRM принимает их. Не роняем весь большой прогон:
            // только такие окончательно отклонённые задания безопасно доздаём
            // через CRM, предварительно проверив точные имена на дубли.
            var visualFallback = jobs.Where(j => j.State == "err" && IsPhoneContentRejected(j.Error))
                                     .GroupBy(j => (j.RowNum, j.Phone, j.Ptype, j.BaseName))
                                     .ToList();
            if (verified && visualFallback.Count > 0 && !ct.IsCancellationRequested && !throttle.GaveUp)
            {
                log(SEP, LogLevel.Dim);
                log($"🌐 API отклонил {visualFallback.Sum(g => g.Count())} проектов по содержимому — " +
                    $"безопасно доздаю через CRM ({visualFallback.Count} карточек)...", LogLevel.Warn);

                try
                {
                    await EnsureVerifyBrowserAsync(ct);
                    foreach (var group in visualFallback)
                    {
                        ct.ThrowIfCancellationRequested();
                        _pauseGate.Wait(ct);
                        // Групповая сверка выше уже исключила существующие проекты.
                        var missing = group.ToList();
                        var opPrefixes = missing.Select(j => j.OpPrefix).Distinct().ToArray();
                        var sample = missing[0];
                        try
                        {
                            await Task.Run(() => verifyBrowser!.CreateProject(
                                sample.Phone, sample.Ptype, opts.SourceType, opts.Tag ?? "",
                                opts.RegionNames, opts.Limit, opts.Days, sample.Rec.Site,
                                opts.SiteUrl, opPrefixes), ct);

                            foreach (var j in missing)
                            {
                                j.State = "ok";
                                j.Error = null;
                                journal?.Record(j.FullName, j.RowNum, "ok", "создан через резервный визуальный режим");
                            }
                            log($"   ✅ {sample.BaseName}: создан через CRM ({string.Join(", ", opPrefixes)})", LogLevel.Ok);
                        }
                        catch (UnconfirmedSaveException ex)
                        {
                            foreach (var job in missing)
                            {
                                job.State = "unknown";
                                job.Error = ex.Message;
                                journal?.Record(job.FullName, job.RowNum, job.State, job.Error);
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (InvalidOperationException ex) when (IsExistingPhoneRejected(ex.Message, sample.Phone))
                        {
                            foreach (var job in missing)
                                MarkExistingPhone(job, ex.Message);
                            log($"   ⏭ {sample.BaseName}: CRM отклонила создание, номер уже есть в другом проекте.", LogLevel.Info);
                        }
                        catch (Exception ex)
                        {
                            foreach (var j in missing)
                                j.Error = $"API отклонил номер; визуальная добивка: {ex.Message}";
                            log($"   ❌ {sample.BaseName}: визуальная добивка не удалась: {ex.Message}", LogLevel.Err);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    log($"⚠ Резервный визуальный режим не запустился: {ex.Message}", LogLevel.Err);
                }
            }

            if (visualFallback.Count > 0 && verified && jobs.Any(j => j.State == "unknown"))
                await ReconcileAsync("🔍 Проверяю резервное сохранение...", unknownOnly: true);

            if (ct.IsCancellationRequested) endNote = "остановлено пользователем";
            else if (throttle.GaveUp) endNote = "сервис не восстановился";
            else if (jobs.Any(j => j.State == "skipped")) endNote = "исчерпаны попытки";
            else if (!verified || jobs.Any(j => j.State == "unknown")) endNote = "требуется сверка";
            completed = endNote == "" && jobs.All(j => j.State is "ok" or "dup" or "err");

            void MarkExistingPhone(ApiJob job, string? reason)
            {
                job.State = "dup";
                job.Error = null;
                statsSkipped++;
                detailsSkipped.Add($"{job.FullName} (номер уже есть в CRM)");
                journal?.Record(job.FullName, job.RowNum, "dup", reason);
            }

            // Локальная функция: подтягивает состояние с сервера и чинит статусы
            async Task<bool> ReconcileAsync(string title, bool unknownOnly = false)
            {
                foreach (var duplicate in jobs.Where(j => j.State == "err" && IsExistingPhoneRejected(j.Error, j.Phone)))
                    MarkExistingPhone(duplicate, duplicate.Error);
                var needCheck = jobs.Where(j => j.State == "unknown" ||
                    (!unknownOnly && !ct.IsCancellationRequested && !throttle.GaveUp &&
                     j.State == "err" && IsPhoneContentRejected(j.Error))).ToList();
                if (needCheck.Count == 0) return true;

                log(title, LogLevel.Info);
                cb.StatusTextChanged?.Invoke("🔍 Проверка результатов...");

                // После остановки оставляем время на подтверждение отправленных запросов.
                int seconds = ct.IsCancellationRequested ? 90 : Math.Clamp(90 + 15 * (needCheck.Count / 20), 90, 1800);
                using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
                using var stopRegistration = ct.Register(() => verifyCts.CancelAfter(TimeSpan.FromSeconds(90)));
                var vct = verifyCts.Token;

                ExistingProjectsSnapshot verify;
                try
                {
                    // Никогда не вызываем gck_projects для финальной сверки.
                    // На больших кабинетах endpoint формирует весь многотысячный
                    // массив в PHP, исчерпывает память и отвечает 502. Проверяем
                    // только проекты текущего запуска через штатный точечный поиск CRM.
                    verify = await VerifyExactlyInBrowserAsync(
                        needCheck.SelectMany(j => new[] { j.FullName, j.BaseName }), vct);
                    log($"   ✅ Точечная сверка через CRM: найдено {verify.FullNames.Count}.", LogLevel.Ok);
                }
                catch (Exception ex)
                {
                    log($"⚠ Точечная сверка не удалась: {ex.Message}. " +
                        "Неподтверждённые проекты не повторяю вслепую.", LogLevel.Warn);
                    return false;
                }

                int rescued = 0;
                foreach (var j in needCheck)
                {
                    if (!verify.FullNames.Contains(j.FullName) && verify.BaseNames.Contains(j.BaseName))
                    {
                        MarkExistingPhone(j, "проект без префикса уже существует");
                        continue;
                    }
                    if (verify.FullNames.Contains(j.FullName))
                    {
                        j.State = "ok";
                        j.Error = null;
                        rescued++;
                        journal?.Record(j.FullName, j.RowNum, "ok", "подтверждён сверкой");
                    }
                }
                if (rescued > 0)
                    log($"   ✅ Сверка нашла на сервере ещё {rescued} проектов — засчитал как созданные.", LogLevel.Ok);
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            log("⏹ Остановлено пользователем", LogLevel.Warn);
            endNote = "остановлено пользователем";
        }
        catch (FatalApiException fx)
        {
            log($"🛑 API отказал в доступе: {fx.Message}. Прогон остановлен.", LogLevel.Err);
            endNote = "отказ доступа";
        }
        catch (Exception ex)
        {
            log($"💥 Непредвиденная ошибка: {ex.GetType().Name}: {ex.Message}", LogLevel.Err);
            endNote = ex.GetType().Name;
        }
        finally
        {
            sw.Stop();
            try
            {
                await FinalizeAsync();
            }
            catch (Exception ex)
            {
                log($"⚠ Ошибка при завершении: {ex.Message}", LogLevel.Err);
            }

            if (completed && jobs.All(j => j.State is "ok" or "dup")) journal?.Finish();
            journal?.Dispose();
            throttle?.Dispose();
            verifyBrowser?.Quit();

            IsRunning = false;
            IsPaused = false;
            _cts?.Dispose();
            _cts = null;
        }

        // ── Фаза 4: финал. Выполняется ВСЕГДА и ровно один раз ───────────
        async Task FinalizeAsync()
        {
            if (finalizeRan) return;
            finalizeRan = true;
            if (workRecs.Count == 0 || (jobs.Count == 0 && !completed)) return;

            int elapsed = (int)sw.Elapsed.TotalSeconds;

            int created  = jobs.Count(j => j.State == "ok");
            int failed   = jobs.Count(j => j.State == "err");
            int uncertain = jobs.Count(j => j.State == "unknown");
            int untouched = jobs.Count(j => j.State is "" or "skipped");

            var detailsCreated = jobs.Where(j => j.State == "ok").Select(j => j.FullName).ToList();
            var detailsFailed  = jobs.Where(j => j.State == "err")
                                     .Select(j => $"{j.FullName} — {j.Error ?? "не создан"}").ToList();
            detailsFailed.AddRange(jobs.Where(j => j.State == "unknown")
                .Select(j => $"{j.FullName} — требуется сверка ({j.Error})"));
            if (untouched > 0)
                detailsFailed.AddRange(jobs.Where(j => j.State is "" or "skipped")
                                           .Select(j => $"{j.FullName} — не обработан ({endNote})"));

            // ── Подсветка строк + сбор ячеек для раскраски ───────────────
            var byRow = jobs.GroupBy(j => j.RowNum).ToDictionary(g => g.Key, g => g.ToList());
            var paint = new List<GoogleSheetsService.CellPaint>();
            int phonesOk = 0;

            foreach (var rec in workRecs)
            {
                byRow.TryGetValue(rec.RowNum, out var rowJobs);
                rowJobs ??= new List<ApiJob>();

                bool anyOk = rowJobs.Any(j => j.State == "ok");
                bool anyFail = rowJobs.Any(j => j.State == "err");
                bool pending = rowJobs.Any(j => j.State is "unknown" or "skipped" or "");
                bool anyDup = rowJobs.Any(j => j.State == "dup") ||
                    dupPhones.Contains((rec.Op, "O", rec.RowNum)) || dupPhones.Contains((rec.Mg, "M", rec.RowNum));
                if (rec.Status != "no_site")
                    cb.RowStatusChanged?.Invoke(rec, anyFail ? "err" : pending ? "unknown" :
                        anyOk ? "ok" : anyDup ? "skip" : "");

                foreach (var group in rowJobs.GroupBy(j => j.Ptype))
                {
                    var color = CellColor(group);
                    if (color == "") continue;
                    if (color == "yellow") phonesOk++;
                    paint.Add(new GoogleSheetsService.CellPaint(rec.RowNum, group.Key == "O" ? 2 : 3, color));
                    if (group.Key == "O" && rec.Op == rec.Mg)
                        paint.Add(new GoogleSheetsService.CellPaint(rec.RowNum, 3, "pink"));
                }
            }

            // ── Раскраска Google Таблицы — одним пакетом, с ожиданием ────
            if (!opts.UseManualTable && App.Sheets.CurrentSpreadsheetId != null && paint.Count > 0)
            {
                log($"🎨 Крашу {paint.Count} ячеек в Google Таблице...", LogLevel.Info);
                int painted = await App.Sheets.ColorCellsAsync(paint, s => log("   ⚠ " + s, LogLevel.Warn));
                if (painted == paint.Count)
                    log($"   ✅ Закрашено {painted} ячеек", LogLevel.Dim);
                else
                    log($"   ⚠ Закрашено {painted} из {paint.Count} — остальное не прошло, проверь таблицу.",
                        LogLevel.Warn);
            }

            // ── Итог в лог ───────────────────────────────────────────────
            log(SEP, LogLevel.Dim);
            log($"  ✅  Создано проектов:    {created}", LogLevel.Ok);
            log($"  📞  Полностью телефонов: {phonesOk}", LogLevel.Info);
            if (statsSkipped > 0)
                log($"  ⏭   Пропущено (дубли):  {statsSkipped}", LogLevel.Dim);
            if (failed > 0)
            {
                log($"  ❌  Не созданы:          {failed}", LogLevel.Err);
                foreach (var d in detailsFailed.Take(Math.Min(20, failed))) log($"       ❌ {d}", LogLevel.Err);
                if (failed > 20) log($"       ... и ещё {failed - 20}", LogLevel.Err);
            }
            if (uncertain > 0)
                log($"  ⏳  Требуется сверка: {uncertain}. Подробности в истории.", LogLevel.Warn);
            if (untouched > 0)
                log($"  ⏸   Не обработано:      {untouched} ({endNote})", LogLevel.Warn);
            if (throttle is { BreakerTrips: > 0 })
                log($"  ⛔  Сервис падал:        {throttle.BreakerTrips} раз, простой " +
                    $"{throttle.StalledSeconds / 60:00}:{throttle.StalledSeconds % 60:00}", LogLevel.Warn);
            log(SEP, LogLevel.Dim);
            var summary = !completed ? "⏸ Прогон прерван" : failed > 0 ? "Завершено с ошибками" : "✅ Готово";
            log($"{summary}  ⏱ {elapsed / 60:00}:{elapsed % 60:00}", LogLevel.Bold);
            log(SEP, LogLevel.Dim);

            if ((!completed || failed > 0) && res.ResumeEnabled && journal?.CanResume == true)
                log("↩ Очередь сохранена. При следующем запуске можно сверить её с CRM и продолжить.",
                    LogLevel.Warn);

            cb.StatsChanged?.Invoke(created, statsSkipped, failed);
            int all = created + statsSkipped + failed + untouched + uncertain;
            cb.ProgressChanged?.Invoke(all - untouched - uncertain, Math.Max(1, all));
            cb.StatusTextChanged?.Invoke(
                $"{summary}. Создано {created}, пропущено {statsSkipped}, ошибок {failed}" +
                (uncertain + untouched > 0 ? $", осталось {uncertain + untouched}" : "") +
                $"  ⏱ {elapsed / 60:00}:{elapsed % 60:00}");

            // ── История ──────────────────────────────────────────────────
            App.History.Add(new SessionHistory
            {
                Date           = DateTime.Now.ToString("dd.MM.yyyy HH:mm"),
                Site           = opts.Site,
                Mode           = completed ? "🚀 API" : "🚀 API (прервано)",
                Created        = created,
                Skipped        = statsSkipped,
                Errors         = failed + untouched + uncertain,
                ElapsedSeconds = elapsed,
                Details        = BuildDetailsReport(opts, created, statsSkipped, failed + untouched + uncertain,
                                                    phonesOk, dupPhones.Count,
                                                    detailsCreated, detailsSkipped, detailsFailed,
                                                    elapsed),
            });

            if (!ct.IsCancellationRequested && failed > 0) App.Sound.PlayError();
            else if (completed) App.Sound.PlayDone();
        }
    }

    internal static string CellColor(IEnumerable<ApiJob> jobs)
    {
        if (jobs.Any(j => j.State is "unknown" or "skipped" or "")) return "";
        if (jobs.Any(j => j.State == "err")) return "red";
        return jobs.Any(j => j.State == "ok") ? "yellow" : "";
    }

    internal static IEnumerable<PhoneRecord> ApplyRange(IEnumerable<PhoneRecord> records, BotRunOptions opts)
        => records.Where(r => r.RowNum >= Math.Max(1, opts.RangeFrom)
                              && (!opts.RangeTo.HasValue || r.RowNum <= opts.RangeTo.Value));

    internal static bool IsExistingPhoneRejected(string? error, string phone)
        => !string.IsNullOrWhiteSpace(error) && !string.IsNullOrWhiteSpace(phone)
           && System.Text.RegularExpressions.Regex.IsMatch(error,
               @"\bномер\s+" + System.Text.RegularExpressions.Regex.Escape(phone) + @"\s+уже\s+есть\s+в\s+проекте\b",
               System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static bool IsPhoneContentRejected(string? error)
        => !string.IsNullOrWhiteSpace(error)
           && (error.Contains("Введите номера телефонов", StringComparison.OrdinalIgnoreCase)
               || error.Contains("Нет корректных номеров", StringComparison.OrdinalIgnoreCase));
}
