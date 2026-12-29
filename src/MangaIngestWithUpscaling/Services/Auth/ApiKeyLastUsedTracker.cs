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
        if (!TryClaimUpdateWindow(apiKeyId, utcNow, out DateTime? previous))
        {
            return;
        }

        _ = PersistAsync(apiKeyId, utcNow, previous);
    }

    internal async Task<bool> RecordUseAsync(
        int apiKeyId,
        DateTime utcNow,
        CancellationToken cancellationToken = default
    )
    {
        if (!TryClaimUpdateWindow(apiKeyId, utcNow, out DateTime? previous))
        {
            return false;
        }

        return await PersistAsync(apiKeyId, utcNow, previous, cancellationToken);
    }

    public void Remove(int apiKeyId) => _lastPersistedByKeyId.TryRemove(apiKeyId, out _);

    private bool TryClaimUpdateWindow(int apiKeyId, DateTime utcNow, out DateTime? previous)
    {
        while (true)
        {
            if (!_lastPersistedByKeyId.TryGetValue(apiKeyId, out DateTime lastPersisted))
            {
                if (_lastPersistedByKeyId.TryAdd(apiKeyId, utcNow))
                {
                    previous = null;
                    return true;
                }

                continue;
            }

            if (utcNow - lastPersisted < PersistInterval)
            {
                previous = lastPersisted;
                return false;
            }

            if (_lastPersistedByKeyId.TryUpdate(apiKeyId, utcNow, lastPersisted))
            {
                previous = lastPersisted;
                return true;
            }
        }
    }

    private async Task<bool> PersistAsync(
        int apiKeyId,
        DateTime utcNow,
        DateTime? previous,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await dbContext
                .ApiKeys.Where(k => k.Id == apiKeyId)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(k => k.LastUsedAtUtc, utcNow),
                    cancellationToken
                );
            return true;
        }
        catch (Exception ex)
        {
            // Restore the previous claim so a transient DB failure does not suppress updates for 5 min.
            if (previous.HasValue)
            {
                _lastPersistedByKeyId.TryUpdate(apiKeyId, previous.Value, utcNow);
            }
            else
            {
                _lastPersistedByKeyId.TryRemove(new KeyValuePair<int, DateTime>(apiKeyId, utcNow));
            }

            logger.LogDebug(ex, "Failed to update LastUsedAtUtc for API key {ApiKeyId}", apiKeyId);
            return false;
        }
    }
}
