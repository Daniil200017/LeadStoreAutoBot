using System.Text.Json;

namespace LeadStoreAutoBot.Models.Api;

/// <summary>Чем закончился один вызов API — от этого зависит, повторять или нет.</summary>
public enum ApiResultKind
{
    /// <summary>Сервер ответил success. Проект точно создан.</summary>
    Success,

    /// <summary>Сервер ответил и осмысленно отказал (кривые данные, нет прав). Повторять бессмысленно.</summary>
    Rejected,

    /// <summary>Явный временный отказ (например 429) или сбой запроса чтения.</summary>
    Retryable,

    /// <summary>
    /// Таймаут. Запрос мог дойти и отработать, а мог и нет — состояние неизвестно.
    /// НЕ повторяем сразу (иначе рискуем создать дубль), а проверяем на фазе сверки.
    /// </summary>
    Unknown,

    /// <summary>Токен не принят / доступ запрещён. Гонять дальше нет смысла — валим прогон.</summary>
    Fatal,
}

/// <summary>Результат вызова API вместе с телом ответа (если оно было).</summary>
public readonly record struct ApiCallResult(ApiResultKind Kind, JsonElement? Result, string? Error)
{
    public bool IsSuccess => Kind == ApiResultKind.Success;

    /// <summary>Повторяемые сбои — сетевые/серверные, но НЕ таймауты (те отдельно).</summary>
    public bool IsRetryable => Kind == ApiResultKind.Retryable;

    /// <summary>Сбой, который стоит засчитать предохранителю как «сервису плохо».</summary>
    public bool IsServiceTrouble => Kind is ApiResultKind.Retryable or ApiResultKind.Unknown;

    public TimeSpan? RetryAfter { get; init; }

    public static ApiCallResult Ok(JsonElement? result)   => new(ApiResultKind.Success,   result, null);
    public static ApiCallResult Reject(string? e)         => new(ApiResultKind.Rejected,  null,   e);
    public static ApiCallResult Retry(string? e)          => new(ApiResultKind.Retryable, null,   e);
    public static ApiCallResult Timeout(string? e)        => new(ApiResultKind.Unknown,   null,   e);
    public static ApiCallResult Fatal(string? e)          => new(ApiResultKind.Fatal,     null,   e);
}
