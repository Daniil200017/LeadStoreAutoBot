namespace LeadStoreAutoBot.Models;

/// <summary>
/// Настройки живучести API-режима (секция api_* в bot_config.json).
///
/// Дефолты подобраны под нестабильный prostats: лучше чуть медленнее,
/// чем потерять созданные проекты или задолбить лежащий сервис.
/// </summary>
public class ResilienceOptions
{
    /// <summary>Сколько запросов создания летит одновременно. 1 = старое последовательное поведение.</summary>
    public int MaxParallel { get; set; } = 8;

    /// <summary>Минимальный интервал между стартами запросов — общий на все потоки, мс.</summary>
    // Лимит сервиса — 100/с, но стабильный профиль намеренно держим ниже пика.
    public int MinIntervalMs { get; set; } = 50;

    /// <summary>Максимум попыток на один проект при повторяемых ошибках.</summary>
    public int MaxAttempts { get; set; } = 4;

    /// <summary>Таймаут одной попытки, сек. Меньше дефолтных 40 — чтобы зависший запрос не держал слот.</summary>
    public int AttemptTimeoutSec { get; set; } = 25;

    /// <summary>Сколько отказов подряд считаем за «сервис лёг» и врубаем предохранитель.</summary>
    public int BreakerFailures { get; set; } = 6;

    /// <summary>Первая пауза перед проверкой «ожил ли сервис», сек. Дальше удваивается до 5 мин.</summary>
    public int BreakerCooldownSec { get; set; } = 20;

    /// <summary>
    /// Сколько всего ждать восстановления сервиса, мин. По истечении прогон
    /// аккуратно завершается (всё созданное сохраняется). 0 = ждать сколько угодно.
    /// </summary>
    public int BreakerMaxWaitMin { get; set; } = 30;

    /// <summary>Продолжать прерванный прогон с места остановки (журнал на диске).</summary>
    public bool ResumeEnabled { get; set; } = true;

    /// <summary>Приводит значения в разумные рамки — защита от кривого bot_config.json.</summary>
    public ResilienceOptions Sanitized() => new()
    {
        MaxParallel        = Math.Clamp(MaxParallel, 1, 64),
        MinIntervalMs      = Math.Clamp(MinIntervalMs, 0, 10_000),
        MaxAttempts        = Math.Clamp(MaxAttempts, 1, 10),
        AttemptTimeoutSec  = Math.Clamp(AttemptTimeoutSec, 5, 120),
        BreakerFailures    = Math.Clamp(BreakerFailures, 2, 100),
        BreakerCooldownSec = Math.Clamp(BreakerCooldownSec, 5, 600),
        BreakerMaxWaitMin  = Math.Clamp(BreakerMaxWaitMin, 0, 24 * 60),
        ResumeEnabled      = ResumeEnabled,
    };
}
