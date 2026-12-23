using LeadStoreAutoBot.Models;

namespace LeadStoreAutoBot.Services;

/// <summary>Одна и та же последовательность проверок для CRM и локального стенда.</summary>
internal static class ApiRecovery
{
    internal static async Task<T> ReadAsync<T>(Func<Task<T>> lookup, Func<Exception, bool> transient,
                                              Action<int, Exception> beforeDelay, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await lookup().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception ex) when (attempt < 4 && !ct.IsCancellationRequested && transient(ex))
            {
                int seconds = 3 << (attempt - 1);
                beforeDelay(seconds, ex);
                await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
            }
        }
    }

    // Не сбрасываем State перед повтором. Если нажали Стоп в очереди, останется unknown.
    internal static async Task<bool> RunAsync(IReadOnlyList<ApiJob> jobs, int maxAttempts, ApiThrottle throttle,
        Func<string, bool, Task<bool>> verify, Func<List<ApiJob>, Task> resend, CancellationToken ct)
    {
        for (int round = 1; ; round++)
        {
            if (round > 1 && !jobs.Any(j => j.State == "unknown" || j.State == "err")) return true;
            if (!await verify("🔍 Сверяю результат с CRM...", false)) return false;
            if (round >= Math.Min(4, maxAttempts) || ct.IsCancellationRequested || throttle.GaveUp ||
                !jobs.Any(j => j.State == "unknown" && j.Attempts < maxAttempts)) return true;

            await Task.Delay(TimeSpan.FromSeconds(3 << (round - 1)), ct);
            if (!await verify("🔍 Повторно проверяю отсутствующие карточки...", true)) return false;
            var missing = jobs.Where(j => j.State == "unknown" && j.Attempts < maxAttempts).ToList();
            if (missing.Count == 0 || ct.IsCancellationRequested || throttle.GaveUp) return true;
            await resend(missing);
        }
    }
}
