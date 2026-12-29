using Microsoft.Extensions.Caching.Memory;

namespace MangaIngestWithUpscaling.Services.Auth;

/// <summary>
/// Centralizes API key authentication cache key construction and invalidation.
/// </summary>
[RegisterSingleton]
public sealed class ApiKeyCacheInvalidator(IMemoryCache cache)
{
    public static string GetCacheKey(string keyHash) => $"ApiKeyAuth_{keyHash}";

    public void Invalidate(string? keyHash)
    {
        if (!string.IsNullOrWhiteSpace(keyHash))
        {
            cache.Remove(GetCacheKey(keyHash));
        }
    }
}
