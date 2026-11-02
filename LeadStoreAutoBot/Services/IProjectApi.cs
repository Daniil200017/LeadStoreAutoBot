using LeadStoreAutoBot.Models.Api;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Минимальный контракт CRM-API, который нужен движку создания проектов.
/// Введён чтобы <see cref="ApiBatchRunner"/> можно было прогнать на симуляторе
/// падающего сервиса (см. --selftest-api), не трогая боевой prostats.
/// </summary>
public interface IProjectApi
{
    /// <summary>Создать один проект. Классификацию ошибок делает реализация.</summary>
    Task<ApiCallResult> CreateProjectAsync(string token, ProjectCreateRequest request,
                                           int timeoutSec, CancellationToken ct);

    /// <summary>Снимок существующих проектов — для дублей и финальной сверки.</summary>
    Task<ExistingProjectsSnapshot> GetExistingProjectsAsync(string token, CancellationToken ct = default);

    /// <summary>
    /// То же, но с настраиваемыми повторами. Список нужен и в начале (дубли), и в конце
    /// (сверка) — терять его из-за одного таймаута нельзя.
    /// </summary>
    Task<ExistingProjectsSnapshot> GetExistingProjectsAsync(
        string token, int attempts, int timeoutSec, Action<string>? onRetry, CancellationToken ct);

    /// <summary>Дешёвая проверка «сервис жив». Используется предохранителем.</summary>
    Task<bool> PingAsync(string token, int timeoutSec, CancellationToken ct);
}
