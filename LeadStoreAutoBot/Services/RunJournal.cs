using LeadStoreAutoBot.Models;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Снимок очереди до первого запроса и журнал ответов API рядом с программой.
/// При восстановлении источником подтверждения служит актуальная сверка с CRM.
/// Старый формат start/job/end используется изолированным тестом остановки.
/// </summary>
public sealed class RunJournal : IDisposable
{
    private readonly object _sync = new();
    private readonly StreamWriter? _w;

    public sealed record Row(int Number, string Site, string Op, string Mg);
    public sealed record Snapshot(string Path, string Tag, DateTime Started, string Sheet, Row[] Rows,
        string[] Operators, int Limit, string[] Days, int[] Regions, string[] RegionNames, int From, int? To);
    private string? _queuePath;

    private static string Prefix(BotRunOptions opts, bool api)
        => $"queue-{(api ? "api" : "visual")}-{BotRunner.CabinetCacheKey(api ? opts : opts with { ApiToken = "" })}-";

    internal static IEnumerable<Snapshot> Queues(BotRunOptions opts, bool api, string? folder = null)
    {
        string[] files;
        try { files = Directory.GetFiles(folder ?? AppPaths.BaseDirectory, Prefix(opts, api) + "*.jsonl"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var file in files.OrderByDescending(File.GetLastWriteTimeUtc))
        {
            Snapshot? data;
            try
            {
                data = JsonSerializer.Deserialize<Snapshot>(File.ReadLines(file).First(), Json);
            }
            catch { continue; }
            if (data is { Rows.Length: > 0, Operators.Length: > 0, Days: not null, Regions: not null, RegionNames: not null, Sheet: not null }) yield return data with { Path = file };
        }
    }

    private static Row[] Freeze(IEnumerable<PhoneRecord> rows)
        => rows.Select(r => new Row(r.RowNum, r.Site, r.Op, r.Mg)).ToArray();

    internal static void ValidateRows(BotRunOptions opts, IEnumerable<PhoneRecord> rows)
    {
        if (opts.ResumeFrom is { } saved && !saved.Rows.SequenceEqual(Freeze(rows)))
            throw new InvalidOperationException("Строки изменились. Очередь сохранена. Проверьте таблицу и начните новый прогон.");
    }

    internal static RunJournal? SaveQueue(BotRunOptions opts, List<PhoneRecord> rows, bool api, string? folder = null)
    {
        ValidateRows(opts, rows);
        if (opts.Resilience?.ResumeEnabled == false) return null;
        var id = Guid.NewGuid().ToString("N");
        string path = opts.ResumeFrom?.Path ?? Path.Combine(folder ?? AppPaths.BaseDirectory, Prefix(opts, api) + id + ".jsonl");
        if (opts.ResumeFrom == null)
        {
            var snapshot = new Snapshot("", opts.Tag, DateTime.Now, opts.UseManualTable ? "" : opts.SheetUrl,
                Freeze(rows), opts.Operators.Select(o => o.Prefix).ToArray(), opts.Limit, opts.Days,
                opts.RegionCodes, opts.RegionNames, opts.RangeFrom, opts.RangeTo);
            var temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot, Json) + Environment.NewLine));
                stream.Flush(true);
            }
            File.Move(temp, path);
        }
        var writer = new StreamWriter(path, true, new UTF8Encoding(false)) { AutoFlush = true };
        return new RunJournal(id, writer) { _queuePath = path };
    }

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
        if (_queuePath != null)
        {
            Dispose();
            try { File.Delete(_queuePath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return;
        }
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
