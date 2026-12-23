using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using LeadStoreAutoBot.Services;

namespace LeadStoreAutoBot;

public partial class App : Application
{
    public static ConfigService        Config  { get; } = new();
    public static HistoryService       History { get; } = new();
    public static LogService           Log     { get; } = new();
    public static ThemeService         Theme   { get; } = new();
    public static GoogleSheetsService  Sheets  { get; } = new();
    public static ProstatsApi          Api     { get; } = new();
    public static BotRunner            Bot     { get; } = new(Api);
    public static SoundService         Sound   { get; } = new();

    public static Models.BotConfig CurrentConfig { get; private set; } = new();

    private bool _configLoaded;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Диагностика операторов: LeadStoreAutoBot.exe --detect-operators
        if (e.Args.Any(a => a.Equals("--detect-operators", StringComparison.OrdinalIgnoreCase)))
        {
            RunOperatorDetection();
            Shutdown();
            return;
        }

        // Проверка живучести API-движка на симуляторе падающего сервиса:
        // LeadStoreAutoBot.exe --selftest-api   → api_selftest.txt
        if (e.Args.Any(a => a.Equals("--selftest-api", StringComparison.OrdinalIgnoreCase)))
        {
            RunApiSelfTest(e.Args);
            Shutdown();
            return;
        }

        // Замер визуального режима на поддельной CRM:
        // LeadStoreAutoBot.exe --selftest-selenium [--show]   -> selenium_selftest.txt
        if (e.Args.Any(a => a.Equals("--selftest-selenium", StringComparison.OrdinalIgnoreCase)))
        {
            RunSeleniumSelfTest(e.Args);
            Shutdown();
            return;
        }

        CurrentConfig = Config.Load();
        _configLoaded = true;
        Theme.Apply(CurrentConfig.Theme, CurrentConfig.Accent);

        Log.Log($"Загружен конфиг: theme={CurrentConfig.Theme}, accent={CurrentConfig.Accent}", LogLevel.Dim);

        // Служебный запуск локальной сборки: открывает обычное окно без проверки
        // GitHub-обновления. Пользовательский ярлык этот параметр не передаёт.
        if (e.Args.Any(a => a.Equals("--skip-update", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var main = new MainWindow();
                MainWindow = main;
                main.Show();
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(AppPaths.BaseDirectory, "startup_error.txt"), ex.ToString());
                Shutdown(-1);
            }
            return;
        }

        // Окно проверки обновлений — оно само откроет MainWindow.
        var splash = new UpdateWindow();
        splash.Show();
    }

    /// <summary>
    /// Прогон API-движка против симулятора падающего сервиса.
    /// <c>--selftest-api</c> — обычный прогон (параллельность 5),
    /// <c>--selftest-api 1</c> — то же на одном потоке, для сравнения скорости,
    /// <c>--selftest-api stop</c> — сценарий «Стоп посреди прогона».
    /// </summary>
    private static void RunApiSelfTest(string[] args)
    {
        string text;
        var arg = args.SkipWhile(a => !a.Equals("--selftest-api", StringComparison.OrdinalIgnoreCase))
                      .Skip(1).FirstOrDefault() ?? "";
        try
        {
            System.Threading.Tasks.Task<string> task = arg.ToLowerInvariant() switch
            {
                // Сценарий «Стоп посреди прогона»
                "regression" => System.Threading.Tasks.Task.Run(Services.ApiRegressionTests.RunAsync),
                "stop"   => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunCancelScenarioAsync()),
                // Замер скорости: как работал старый код (последовательно, пауза 500 мс, таймаут 40 с)
                "legacy" => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunAsync(
                                rows: 40, parallel: 1, minIntervalMs: 500, timeoutSec: 40)),
                // Замер скорости: новый режим на тех же данных и той же «поломанности» сервиса
                "fast"   => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunAsync(
                                rows: 40, parallel: 5, minIntervalMs: 120, timeoutSec: 25)),
                // Те же замеры, но сервис здоров — чистый выигрыш от параллельности
                "healthy-legacy" => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunAsync(
                                rows: 40, parallel: 1, minIntervalMs: 500, timeoutSec: 40, healthy: true)),
                "healthy-fast"   => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunAsync(
                                rows: 40, parallel: 5, minIntervalMs: 120, timeoutSec: 25, healthy: true)),
                "stable" => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunAsync(
                                rows: 200, parallel: 8, minIntervalMs: 50, timeoutSec: 25, healthy: true)),
                "stable-flaky" => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunAsync(
                                rows: 60, parallel: 8, minIntervalMs: 50, timeoutSec: 25)),
                // Новый боевой профиль под лимит 100 запросов/с.
                "100rps" => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunAsync(
                                rows: 200, parallel: 32, minIntervalMs: 10, timeoutSec: 25, healthy: true)),
                "100rps-flaky" => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunAsync(
                                rows: 60, parallel: 32, minIntervalMs: 10, timeoutSec: 25)),
                _        => System.Threading.Tasks.Task.Run(() => Services.ApiSelfTest.RunAsync(
                                parallel: int.TryParse(arg, out var n) ? n : 5)),
            };

            text = task.Wait(TimeSpan.FromMinutes(15))
                ? task.Result
                : "ОШИБКА: самопроверка не уложилась в 15 минут.";
        }
        catch (Exception ex)
        {
            text = "ОШИБКА: " + ex;
        }

        var path = Path.Combine(Services.AppPaths.BaseDirectory, "api_selftest.txt");
        try { File.WriteAllText(path, text, Encoding.UTF8); } catch { }
        try { Console.Out.Write(text); Console.Out.Flush(); } catch { }
    }

    /// <summary>Замер визуального режима против поддельной CRM.</summary>
    private static void RunSeleniumSelfTest(string[] args)
    {
        bool headless = !args.Any(a => a.Equals("--show", StringComparison.OrdinalIgnoreCase));
        string text;
        try
        {
            bool diag   = args.Any(a => a.Equals("--diag", StringComparison.OrdinalIgnoreCase));
            bool reject = args.Any(a => a.Equals("--reject", StringComparison.OrdinalIgnoreCase));
            bool parallel = args.Any(a => a.Equals("--parallel", StringComparison.OrdinalIgnoreCase));
            bool sources = args.Any(a => a.Equals("--sources", StringComparison.OrdinalIgnoreCase));
            bool live = args.Any(a => a.Equals("--live", StringComparison.OrdinalIgnoreCase));
            bool liveLookup = args.Any(a => a.Equals("--live-lookup", StringComparison.OrdinalIgnoreCase));
            bool liveDetect = args.Any(a => a.Equals("--live-detect", StringComparison.OrdinalIgnoreCase));
            var task =
                  liveDetect ? System.Threading.Tasks.Task.Run(
                             () => Services.SeleniumSelfTest.RunLiveDetectScenarioAsync(
                                 Environment.GetEnvironmentVariable("LEADSTORE_LIVE_LOGIN") ?? "",
                                 Environment.GetEnvironmentVariable("LEADSTORE_LIVE_PASSWORD") ?? "",
                                 Environment.GetEnvironmentVariable("LEADSTORE_SOURCE") ?? "calls",
                                 headless: headless))
                : liveLookup ? System.Threading.Tasks.Task.Run(
                             () => Services.SeleniumSelfTest.RunLiveLookupScenarioAsync(
                                 Environment.GetEnvironmentVariable("LEADSTORE_LIVE_LOGIN") ?? "",
                                 Environment.GetEnvironmentVariable("LEADSTORE_LIVE_PASSWORD") ?? "",
                                 (Environment.GetEnvironmentVariable("LEADSTORE_LOOKUP_NAMES") ?? "")
                                     .Split('|', StringSplitOptions.RemoveEmptyEntries),
                                 headless: headless))
                : live   ? System.Threading.Tasks.Task.Run(
                             () => Services.SeleniumSelfTest.RunLiveScenarioAsync(
                                 Environment.GetEnvironmentVariable("LEADSTORE_LIVE_LOGIN") ?? "",
                                 Environment.GetEnvironmentVariable("LEADSTORE_LIVE_PASSWORD") ?? "",
                                 headless: headless))
                : diag   ? System.Threading.Tasks.Task.Run(
                             () => Services.SeleniumSelfTest.RunDiagnosticsScenarioAsync(headless: headless))
                : reject ? System.Threading.Tasks.Task.Run(
                             () => Services.SeleniumSelfTest.RunRejectScenarioAsync(headless: headless))
                : parallel ? System.Threading.Tasks.Task.Run(
                             () => Services.SeleniumSelfTest.RunParallelScenarioAsync(headless: headless))
                : sources ? System.Threading.Tasks.Task.Run(
                             () => Services.SeleniumSelfTest.RunSourceTypesScenarioAsync(headless: headless))
                :          System.Threading.Tasks.Task.Run(
                             () => Services.SeleniumSelfTest.RunAsync(headless: headless));
            text = task.Wait(TimeSpan.FromMinutes(20))
                ? task.Result
                : "ОШИБКА: замер не уложился в 20 минут.";
        }
        catch (Exception ex)
        {
            text = "ОШИБКА: " + ex;
        }

        var path = Path.Combine(Services.AppPaths.BaseDirectory, "selenium_selftest.txt");
        try { File.WriteAllText(path, text, Encoding.UTF8); } catch { }
        try { Console.Out.Write(text); Console.Out.Flush(); } catch { }
    }

    /// <summary>Диагностика src-кодов операторов.</summary>
    private static void RunOperatorDetection()
    {
        var sb = new StringBuilder();
        try
        {
            var cfg = Config.Load();
            var token = cfg.ApiToken;
            if (string.IsNullOrWhiteSpace(token))
            {
                sb.AppendLine("ОШИБКА: в bot_config.json пустой api_token.");
            }
            else
            {
                var task = System.Threading.Tasks.Task.Run(() => Services.OperatorDetector.DetectAsync(Api, token));
                if (!task.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException("API не ответил за 60 сек.");
                var guesses = task.Result;
                if (guesses.Count == 0)
                {
                    sb.AppendLine("Не найдено проектов с префиксом B1_/B2_/B3_/B4_.");
                }
                else
                {
                    sb.AppendLine("Операторы, найденные на аккаунте:");
                    sb.AppendLine("");
                    foreach (var g in guesses)
                        sb.AppendLine($"{g.Prefix}   (проектов: {g.Count}, пример: {g.Example})");
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("ОШИБКА: " + ex.Message);
        }

        var text = sb.ToString();
        try { File.WriteAllText(Services.AppPaths.OperatorsDetectPath, text, Encoding.UTF8); } catch { }
        try { Console.Out.Write(text); Console.Out.Flush(); } catch { }
    }


    protected override void OnExit(ExitEventArgs e)
    {
        if (_configLoaded) Config.Save(CurrentConfig);
        base.OnExit(e);
    }
}
