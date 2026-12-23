using System.IO;
using System.Text;
using System.Text.Json;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Журнал прогона на диске (JSONL рядом с exe, <c>bot_run_journal.jsonl</c>).
///
/// Зачем: если приложение убьют, комп уснёт или вырубят свет посреди прогона,
/// без журнала мы теряем ВСЁ — что успели создать, что было дублем, что упало.
/// Каждый результат пишется на диск сразу, поэтому потерять можно максимум
/// один запрос, который был в полёте.
///
/// Формат — по строке на событие:
///   {"t":"start","run":"...","ts":"...","sheet":"...","tag":"...","total":123}
///   {"t":"job","name":"B1_79001112233_site_O","row":12,"state":"ok"}
///   {"t":"end","run":"...","ts":"..."}
/// Отсутствие строки "end" = прогон был прерван, его можно продолжить.
/// </summary>
public sealed class RunJournal : IDisposable
{
    private readonly object _sync = new();
    private readonly StreamWriter? _w;

    public string RunId { get; }
    public bool CanResume => _w != null;

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private RunJournal(string runId, StreamWriter? w) { RunId = runId; _w = w; }

    /// <summary>Сведения о прерванном прогоне, найденном в журнале.</summary>
    public sealed record Unfinished(string RunId, string Sheet, string Tag, DateTime Started,
                                    IReadOnlyDictionary<string, string> Done);

    /// <summary>
    /// Начинает новый журнал. Предыдущий (завершённый) затирается — файл не растёт бесконечно.
    /// Любая ошибка записи не фатальна: журнал полезен, но прогон без него тоже поедет.
    /// </summary>
    public static RunJournal Start(string sheet, string tag, int total, string? path = null)
    {
        var runId = Guid.NewGuid().ToString("N")[..12];
        StreamWriter? w = null;
        try
        {
            w = new StreamWriter(path ?? AppPaths.RunJournalPath, append: false, new UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            w.WriteLine(JsonSerializer.Serialize(new
            {
                t = "start",
                run = runId,
                ts = DateTime.Now.ToString("s"),
                sheet,
                tag,
                total,
            }, Json));
        }
        catch
        {
            try { w?.Dispose(); } catch { }
            w = null;
        }
        return new RunJournal(runId, w);
    }

    /// <summary>Пишет результат одного проекта. Вызывается из нескольких потоков.</summary>
    public void Record(string name, int row, string state, string? error = null)
    {
        if (_w == null) return;
        try
        {
            var line = JsonSerializer.Serialize(new { t = "job", name, row, state, err = error }, Json);
            lock (_sync) _w.WriteLine(line);
        }
        catch { /* журнал не должен ронять прогон */ }
    }

    /// <summary>Помечает прогон завершённым — значит продолжать нечего.</summary>
    public void Finish()
    {
        if (_w == null) return;
        try
        {
            var line = JsonSerializer.Serialize(new { t = "end", run = RunId, ts = DateTime.Now.ToString("s") }, Json);
            lock (_sync) _w.WriteLine(line);
        }
        catch { }
    }

    public void Dispose() { try { _w?.Dispose(); } catch { } }

    /// <summary>
    /// Ищет незавершённый прогон. Возвращает null если журнала нет,
    /// он битый или последний прогон закончился штатно.
    /// </summary>
    public static Unfinished? FindUnfinished(string? path = null)
    {
        path ??= AppPaths.RunJournalPath;
        try
        {
            if (!File.Exists(path)) return null;

            string runId = "", sheet = "", tag = "";
            DateTime started = default;
            bool open = false;
            var done = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var raw in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                JsonElement e;
                try { using var d = JsonDocument.Parse(raw); e = d.RootElement.Clone(); }
                catch { continue; }   // обрезанная последняя строка после аварии — просто пропускаем

                var t = e.TryGetProperty("t", out var tv) ? tv.GetString() : null;
                switch (t)
                {
                    case "start":
                        runId  = Str(e, "run");
                        sheet  = Str(e, "sheet");
                        tag    = Str(e, "tag");
                        DateTime.TryParse(Str(e, "ts"), out started);
                        done.Clear();
                        open = true;
                        break;

                    case "job":
                        var name  = Str(e, "name");
                        var state = Str(e, "state");
                        if (!string.IsNullOrEmpty(name)) done[name] = state;
                        break;

                    case "end":
                        open = false;
                        break;
                }
            }

            if (!open || string.IsNullOrEmpty(runId)) return null;
            return new Unfinished(runId, sheet, tag, started, done);
        }
        catch { return null; }
    }

    /// <summary>Забыть прерванный прогон (пользователь отказался продолжать).</summary>
    public static void Discard()
    {
        try { if (File.Exists(AppPaths.RunJournalPath)) File.Delete(AppPaths.RunJournalPath); } catch { }
    }

    private static string Str(JsonElement e, string prop)
        => e.TryGetProperty(prop, out var v) ? v.GetString() ?? "" : "";
}
