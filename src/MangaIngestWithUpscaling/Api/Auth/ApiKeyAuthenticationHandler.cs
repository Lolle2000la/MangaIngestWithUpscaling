using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.Auth;
using MangaIngestWithUpscaling.Shared.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Api.Auth;

public class ApiKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly ApplicationDbContext _context;
    private readonly IMemoryCache _cache;
    private readonly ApiKeyCacheInvalidator? _cacheInvalidator;
    private readonly ApiKeyLastUsedTracker? _lastUsedTracker;

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ApplicationDbContext context,
        IMemoryCache cache,
        ApiKeyCacheInvalidator? cacheInvalidator = null,
        ApiKeyLastUsedTracker? lastUsedTracker = null
    )
        : base(options, logger, encoder)
    {
        _context = context;
        _cache = cache;
        _cacheInvalidator = cacheInvalidator;
        _lastUsedTracker = lastUsedTracker;
    }

    /// <summary>
    /// Handles the authentication by extracting the API key from the Authorization header.
    /// Expects a header in the format: "Authorization: ApiKey YOUR_API_KEY".
    /// </summary>
    /// <returns>AuthenticateResult indicating success or failure.</returns>
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var authHeader))
            return AuthenticateResult.NoResult();

        var authHeaderValue = authHeader.ToString();

        if (!authHeaderValue.StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.Fail("Invalid authentication scheme.");

        var apiKeyValue = authHeaderValue["ApiKey ".Length..].Trim();
        if (string.IsNullOrEmpty(apiKeyValue))
            return AuthenticateResult.Fail("Invalid API Key");

        var currentUtc = TimeProvider.GetUtcNow().UtcDateTime;
        var keyHash = ApiKeyService.HashKey(apiKeyValue);
        var cacheKey = ApiKeyCacheInvalidator.GetCacheKey(keyHash);

        if (
            _cache.TryGetValue(cacheKey, out AuthenticationTicket? cachedTicket)
            && cachedTicket is not null
        )
        {
            if (
                int.TryParse(
                    cachedTicket.Principal.FindFirstValue("apikey_id"),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int cachedKeyId
                )
            )
            {
                _lastUsedTracker?.RecordUse(cachedKeyId, currentUtc);
            }

            return AuthenticateResult.Success(cachedTicket);
        }

        long generationBeforeQuery = _cacheInvalidator?.GetGeneration(keyHash) ?? 0;

        var apiKey = await _context
            .ApiKeys.AsNoTracking()
            .FirstOrDefaultAsync(k => k.KeyHash == keyHash, Context.RequestAborted);

        if (
            apiKey is null
            || string.IsNullOrEmpty(apiKey.KeyHash)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(apiKey.KeyHash),
                Encoding.UTF8.GetBytes(keyHash)
            )
        )
        {
            return AuthenticateResult.Fail("Invalid API Key");
        }

        if (apiKey.RevokedAtUtc is not null || !apiKey.IsActive)
            return AuthenticateResult.Fail("API Key has been revoked");

        if (apiKey.ExpiresAtUtc is not null && apiKey.ExpiresAtUtc <= currentUtc)
            return AuthenticateResult.Fail("Expired API Key");

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, $"apikey:{apiKey.Id}"),
            new(ClaimTypes.Name, apiKey.Name),
            new("apikey_id", apiKey.Id.ToString(CultureInfo.InvariantCulture)),
        };

        foreach (string scope in ApiKeyScopes.ParseScopes(apiKey.Scopes))
        {
            claims.Add(new Claim("scope", scope));
        }

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);

        // Cache ticket for up to 1 minute to balance revocation latency with reducing DB queries.
        var cacheTtl = TimeSpan.FromMinutes(1);
        if (apiKey.ExpiresAtUtc.HasValue)
        {
            var remainingTime = apiKey.ExpiresAtUtc.Value - currentUtc;
            if (remainingTime < cacheTtl)
            {
                cacheTtl = remainingTime > TimeSpan.Zero ? remainingTime : TimeSpan.Zero;
            }
        }

        // Only populate the cache if no invalidation occurred while the DB lookup was in flight.
        if (
            cacheTtl > TimeSpan.Zero
            && (
                _cacheInvalidator is null
                || _cacheInvalidator.GetGeneration(keyHash) == generationBeforeQuery
            )
        )
        {
            _cache.Set(
                cacheKey,
                ticket,
                new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = cacheTtl }
            );
        }

        _lastUsedTracker?.RecordUse(apiKey.Id, currentUtc);

        return AuthenticateResult.Success(ticket);
    }
}
