using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using LeadStoreAutoBot.Models.Api;
using LeadStoreAutoBot.Resources;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Клиент prostats.info API. Эндпоинт: <see cref="Constants.ApiEndpoint"/>.
/// Все запросы — POST JSON, токен в теле.
///
/// Главное отличие от первой версии: ответы КЛАССИФИЦИРУЮТСЯ
/// (см. <see cref="ApiResultKind"/>). Раньше таймаут молча считался успехом —
/// из-за этого статистика врала, а непонятно-созданные проекты никто не перепроверял.
/// Теперь таймаут = Unknown и разбирается на фазе сверки.
/// </summary>
public class ProstatsApi : IProjectApi
{
    private readonly HttpClient _http;

    /// <summary>Сообщения сервера, которые означают «занят, попробуй позже», а не «отказано».</summary>
    private static readonly string[] TransientMarkers =
    {
        "try again", "timeout", "timed out", "busy", "lock", "temporar", "unavailable",
        "too many", "overload", "gateway", "maintenance",
        "повтор", "позже", "занят", "перегруж", "недоступ", "времен",
    };

    /// <summary>Сообщения, после которых гонять дальше бессмысленно — валим весь прогон.</summary>
    private static readonly string[] FatalMarkers =
    {
        "token", "unauthor", "forbidden", "access denied", "invalid key",
        "токен", "доступ запрещ", "не авторизов",
    };

    public ProstatsApi() : this(new HttpClientHandler { AllowAutoRedirect = false }) { }

    internal ProstatsApi(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Базовый вызов API с классификацией результата и таймаутом на попытку.</summary>
    private async Task<ApiCallResult> CallAsync(string token, object payload, int timeoutSec, CancellationToken ct)
    {
        // После отправки POST даже шлюз с 502 не знает, успела ли CRM сохранить проект.
        ApiCallResult Uncertain(string reason) => payload is ProjectCreateRequest
            ? ApiCallResult.Timeout(reason) : ApiCallResult.Retry(reason);

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attemptCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            var dict = new Dictionary<string, object?> { ["token"] = token };
            var elem = JsonSerializer.SerializeToElement(payload);
            foreach (var prop in elem.EnumerateObject())
                dict[prop.Name] = prop.Value;

            using var resp = await _http.PostAsJsonAsync(Constants.ApiEndpoint, dict, attemptCts.Token);
            var body = await resp.Content.ReadAsStringAsync(attemptCts.Token);

            int code = (int)resp.StatusCode;
            if (code == 429)
            {
                var header = resp.Headers.RetryAfter;
                var wait = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
                return ApiCallResult.Retry("HTTP 429") with { RetryAfter = wait };
            }
            if (code == 408 || code >= 500) return Uncertain($"HTTP {code}");
            if (code == 401)
                return ApiCallResult.Fatal("HTTP 401 — API не подтвердил авторизацию");
            if (code == 403)
                return ApiCallResult.Fatal("HTTP 403 — API запретил запрос. Проверьте токен и права на создание проектов в кабинете");

            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement.Clone();
                var status = root.TryGetProperty("status", out var st) ? ElementText(st) : null;
                if (status == "success" && resp.IsSuccessStatusCode)
                {
                    var hasResult = root.TryGetProperty("result", out var res);
                    return ApiCallResult.Ok(hasResult ? res : null);
                }

                var msg = root.TryGetProperty("message", out var m) ? ElementText(m) : null;
                if (status == "success" || (string.IsNullOrEmpty(status) && string.IsNullOrWhiteSpace(msg)))
                    return Uncertain($"Некорректный ответ API (HTTP {code})");
                var text = msg ?? $"API вернул status='{status}'";
                var low = text.ToLowerInvariant();

                if (FatalMarkers.Any(low.Contains))     return ApiCallResult.Fatal(text);
                if (low.Contains("timeout") || low.Contains("timed out") || IsPhpCrash(text))
                    return Uncertain(text);
                if (TransientMarkers.Any(low.Contains)) return ApiCallResult.Retry(text);
                return ApiCallResult.Reject(text);
            }
            catch (JsonException)
            {
                // Не JSON — почти всегда HTML-заглушка nginx/cloudflare при падении бэкенда.
                if (payload is ProjectCreateRequest) return Uncertain($"Ответ не в формате JSON (HTTP {code})");
                var head = body.Length > 160 ? body[..160] : body;
                return ApiCallResult.Retry($"не-JSON ответ (HTTP {code}): {head}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   // это Стоп от пользователя — пробрасываем
        }
        catch (OperationCanceledException)
        {
            // Наш таймаут попытки. Запрос мог дойти и отработать — состояние неизвестно.
            return ApiCallResult.Timeout($"таймаут {timeoutSec} c");
        }
        catch (HttpRequestException ex)
        {
            return Uncertain($"сеть: {ex.Message}");
        }
        catch (Exception ex)
        {
            return Uncertain($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// API иногда возвращает status/message не строкой, а объектом. GetString()
    /// в таком случае бросал исключение, и безопасный автомат ошибочно считал
    /// нормальный ответ сетевым сбоем и повторял запрос на создание.
    /// </summary>
    private static string? ElementText(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) return element.GetString();
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "message", "error", "text", "status", "type", "code" })
                if (element.TryGetProperty(key, out var nested))
                {
                    var value = ElementText(nested);
                    if (!string.IsNullOrWhiteSpace(value)) return value;
                }
        }

        var raw = element.GetRawText();
        return raw.Length <= 500 ? raw : raw[..500];
    }

    /// <inheritdoc/>
    public async Task<ApiCallResult> CreateProjectAsync(string token, ProjectCreateRequest request,
                                                        int timeoutSec, CancellationToken ct)
    {
        var result = await CallAsync(token, request, timeoutSec, ct);

        // PHP мог успеть записать проект, а затем упасть при формировании ответа.
        // Такой HTTP 200 с Fatal error нельзя повторять вслепую: получится дубль.
        if (result.Kind == ApiResultKind.Retryable && IsPhpCrash(result.Error))
            return ApiCallResult.Timeout("сервер упал после обработки запроса; результат требует сверки: " + result.Error);

        return result;
    }

    internal static bool IsPhpCrash(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        return error.Contains("Allowed memory size", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Fatal error", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Maximum execution time", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public async Task<bool> PingAsync(string token, int timeoutSec, CancellationToken ct)
    {
        // gck_projects на больших кабинетах сам по себе падает по памяти/502 и
        // не годится как health-check. Неизвестная лёгкая команда возвращает
        // быстрый 404 JSON: это доказывает, что API живо, не загружая проекты.
        var r = await CallAsync(token, new { command = "ping" }, timeoutSec, ct);
        // Fatal (плохой токен) тоже означает «сервис на связи» — предохранителю этого достаточно,
        // а по токену прогон и так свалится на первом же создании.
        // PHP Fatal error означает, что сервер доступен, но конкретная тяжёлая команда
        // сломалась. Не держим из-за этого очередь на circuit breaker бесконечно.
        return r.Kind is ApiResultKind.Success or ApiResultKind.Rejected or ApiResultKind.Fatal
            || IsPhpCrash(r.Error);
    }

    /// <summary>
    /// Снимок существующих проектов (gck_projects) — 4 индекса для проверки дублей.
    /// Читающий запрос идемпотентен, поэтому здесь свои повторы: список нужен и в
    /// начале (дубли), и в конце (сверка), и терять его нельзя.
    /// </summary>
    public async Task<ExistingProjectsSnapshot> GetExistingProjectsAsync(string token, CancellationToken ct = default)
        => await GetExistingProjectsAsync(token, attempts: 4, timeoutSec: 40, onRetry: null, ct);

    /// <summary>Версия с настраиваемыми повторами — её зовёт BotRunner.</summary>
    public async Task<ExistingProjectsSnapshot> GetExistingProjectsAsync(
        string token, int attempts, int timeoutSec, Action<string>? onRetry, CancellationToken ct)
    {
        string? lastError = null;

        for (int attempt = 1; attempt <= Math.Max(1, attempts); attempt++)
        {
            var r = await CallAsync(token, new { command = "gck_projects" }, timeoutSec, ct);

            if (r.Kind == ApiResultKind.Success)
                return BuildSnapshot(r.Result);

            if (r.Kind == ApiResultKind.Fatal)
                throw new InvalidOperationException(r.Error ?? "токен не принят");

            lastError = r.Error;
            if (attempt < attempts)
            {
                int delay = Math.Min(2000 * (int)Math.Pow(2, attempt - 1), 30_000);
                onRetry?.Invoke($"попытка {attempt}/{attempts} не удалась ({r.Error}), повтор через {delay / 1000} c");
                await Task.Delay(delay, ct);
            }
        }

        throw new InvalidOperationException(lastError ?? "не удалось получить список проектов");
    }

    private static ExistingProjectsSnapshot BuildSnapshot(JsonElement? result)
    {
        var snapshot = new ExistingProjectsSnapshot();
        if (result == null || result.Value.ValueKind != JsonValueKind.Array) return snapshot;

        var prefix = new Regex(@"^B\d+_");
        foreach (var p in result.Value.EnumerateArray())
        {
            if (snapshot.UserId == null)
            {
                foreach (var key in new[] { "user_id", "uid", "wr_id" })
                {
                    if (!p.TryGetProperty(key, out var userIdElement)) continue;
                    var rawUserId = ElementText(userIdElement);
                    if (int.TryParse(rawUserId, out var parsedUserId) && parsedUserId > 0)
                    {
                        snapshot.UserId = parsedUserId;
                        break;
                    }
                }
            }

            string name    = p.TryGetProperty("name", out var n) ? ElementText(n) ?? "" : "";
            string src     = p.TryGetProperty("src",  out var s) ? ElementText(s) ?? "" : "";
            string content = p.TryGetProperty("content", out var c) ? ElementText(c) ?? "" : "";

            if (!string.IsNullOrEmpty(name))
            {
                snapshot.FullNames.Add(name);
                snapshot.BaseNames.Add(prefix.Replace(name, ""));
                snapshot.NameSrc.Add((name, src));
            }
            if (!string.IsNullOrEmpty(content) && !string.IsNullOrEmpty(src))
                snapshot.ContentSrc.Add((content.Trim(), src));
        }
        return snapshot;
    }
}
