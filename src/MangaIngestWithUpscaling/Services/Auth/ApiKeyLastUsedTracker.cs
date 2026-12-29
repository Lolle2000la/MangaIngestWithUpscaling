using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Data;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.Auth;

/// <summary>
/// Throttles persistence of <see cref="ApiKey.LastUsedAtUtc"/> so hot worker streams do not write
/// to the database on every RPC.
/// </summary>
[RegisterSingleton]
public sealed class ApiKeyLastUsedTracker(
    IServiceScopeFactory scopeFactory,
    ILogger<ApiKeyLastUsedTracker> logger
)
{
    private static readonly TimeSpan PersistInterval = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<int, DateTime> _lastPersistedByKeyId = new();

    public void RecordUse(int apiKeyId, DateTime utcNow)
    {
        if (!TryClaimUpdateWindow(apiKeyId, utcNow))
        {
            return;
        }

        _ = PersistAsync(apiKeyId, utcNow);
    }

    public void Remove(int apiKeyId) => _lastPersistedByKeyId.TryRemove(apiKeyId, out _);

    private bool TryClaimUpdateWindow(int apiKeyId, DateTime utcNow)
    {
        while (true)
        {
            if (!_lastPersistedByKeyId.TryGetValue(apiKeyId, out DateTime lastPersisted))
            {
                if (_lastPersistedByKeyId.TryAdd(apiKeyId, utcNow))
                {
                    return true;
                }

                continue;
            }

            if (utcNow - lastPersisted < PersistInterval)
            {
                return false;
            }

            if (_lastPersistedByKeyId.TryUpdate(apiKeyId, utcNow, lastPersisted))
            {
                return true;
            }
        }
    }

    private async Task PersistAsync(int apiKeyId, DateTime utcNow)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await dbContext
                .ApiKeys.Where(k => k.Id == apiKeyId)
                .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedAtUtc, utcNow));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to update LastUsedAtUtc for API key {ApiKeyId}", apiKeyId);
        }
    }
}
