using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace MangaIngestWithUpscaling.Services.Auth;

/// <summary>
/// Centralizes API key authentication cache key construction, invalidation, and generation
/// tracking so an in-flight DB lookup cannot repopulate a ticket invalidated while it ran.
/// </summary>
[RegisterSingleton]
public sealed class ApiKeyCacheInvalidator(IMemoryCache cache)
{
    private readonly ConcurrentDictionary<string, long> _generations = new(StringComparer.Ordinal);

    public static string GetCacheKey(string keyHash) => $"ApiKeyAuth_{keyHash}";

    public long GetGeneration(string keyHash) =>
        string.IsNullOrWhiteSpace(keyHash) ? 0 : _generations.GetValueOrDefault(keyHash);

    public void Invalidate(string? keyHash)
    {
        if (string.IsNullOrWhiteSpace(keyHash))
        {
            return;
        }

        _generations.AddOrUpdate(keyHash, 1, (_, current) => current + 1);
        cache.Remove(GetCacheKey(keyHash));
    }
}
