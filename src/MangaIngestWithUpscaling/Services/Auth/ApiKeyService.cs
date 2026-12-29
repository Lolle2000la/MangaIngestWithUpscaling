using System.Security.Cryptography;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Shared.Auth;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.Auth;

[RegisterScoped]
public sealed class ApiKeyService(
    ApplicationDbContext context,
    ApiKeyCacheInvalidator cacheInvalidator,
    ApiKeyLastUsedTracker lastUsedTracker,
    TimeProvider? timeProvider = null
) : IApiKeyService
{
    public const string KeyPrefixToken = "miwu_";
    public const int DisplayPrefixLength = 13;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Generates a URL- and environment-variable-safe API key with the <c>miwu_</c> prefix.
    /// </summary>
    public static string GeneratePlaintextKey() =>
        KeyPrefixToken + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// Computes the canonical lowercase SHA-256 hex digest of an API key.
    /// </summary>
    public static string HashKey(string plaintextKey)
    {
        ArgumentNullException.ThrowIfNull(plaintextKey);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plaintextKey)));
    }

    public async Task<CreateApiKeyResult> CreateAsync(
        string name,
        string? description,
        IEnumerable<string> scopes,
        DateTime? expiresAtUtc,
        string? createdByUserId,
        CancellationToken cancellationToken = default
    )
    {
        (ApiKey apiKey, string plaintext) = BuildValidatedApiKey(
            name,
            description,
            scopes,
            expiresAtUtc,
            createdByUserId
        );

        context.ApiKeys.Add(apiKey);
        await context.SaveChangesAsync(cancellationToken);

        return new CreateApiKeyResult(apiKey, plaintext);
    }

    public async Task<CreateApiKeyResult> RotateAsync(
        int sourceKeyId,
        string name,
        string? description,
        IEnumerable<string> scopes,
        DateTime? expiresAtUtc,
        ApiKeyRotationMode rotationMode,
        DateTime? sourceExpiresAtUtc,
        string? createdByUserId,
        CancellationToken cancellationToken = default
    )
    {
        if (
            rotationMode
            is not (
                ApiKeyRotationMode.None
                or ApiKeyRotationMode.RevokeImmediately
                or ApiKeyRotationMode.SetSourceExpiry
            )
        )
        {
            throw new ArgumentOutOfRangeException(nameof(rotationMode), rotationMode, null);
        }

        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
        (ApiKey newKey, string plaintext) = BuildValidatedApiKey(
            name,
            description,
            scopes,
            expiresAtUtc,
            createdByUserId,
            now
        );

        DateTime? normalizedSourceExpiry = null;
        if (rotationMode == ApiKeyRotationMode.SetSourceExpiry)
        {
            normalizedSourceExpiry = NormalizeUtc(sourceExpiresAtUtc);
            if (!normalizedSourceExpiry.HasValue || normalizedSourceExpiry.Value <= now)
            {
                throw new ArgumentException(
                    "Old key expiration date must be in the future.",
                    nameof(sourceExpiresAtUtc)
                );
            }
        }

        ApiKey? sourceKey = await context.ApiKeys.FirstOrDefaultAsync(
            k => k.Id == sourceKeyId,
            cancellationToken
        );
        if (sourceKey is null)
        {
            throw new InvalidOperationException($"Source API key {sourceKeyId} was not found.");
        }

        if (
            rotationMode != ApiKeyRotationMode.None
            && (sourceKey.RevokedAtUtc is not null || !sourceKey.IsActive)
        )
        {
            throw new InvalidOperationException("Cannot rotate an already revoked API key.");
        }

        if (
            rotationMode == ApiKeyRotationMode.SetSourceExpiry
            && sourceKey.ExpiresAtUtc is not null
            && sourceKey.ExpiresAtUtc <= now
        )
        {
            throw new InvalidOperationException(
                "Cannot set a grace-period expiration on an already expired API key."
            );
        }

        switch (rotationMode)
        {
            case ApiKeyRotationMode.RevokeImmediately:
                sourceKey.RevokedAtUtc = now;
                sourceKey.IsActive = false;
                break;
            case ApiKeyRotationMode.SetSourceExpiry:
                sourceKey.ExpiresAtUtc = normalizedSourceExpiry;
                break;
            case ApiKeyRotationMode.None:
                break;
        }

        context.ApiKeys.Add(newKey);
        await context.SaveChangesAsync(cancellationToken);

        if (rotationMode != ApiKeyRotationMode.None)
        {
            cacheInvalidator.Invalidate(sourceKey.KeyHash);
            if (rotationMode == ApiKeyRotationMode.RevokeImmediately)
            {
                lastUsedTracker.Remove(sourceKey.Id);
            }
        }

        return new CreateApiKeyResult(newKey, plaintext);
    }

    private (ApiKey ApiKey, string Plaintext) BuildValidatedApiKey(
        string name,
        string? description,
        IEnumerable<string> scopes,
        DateTime? expiresAtUtc,
        string? createdByUserId,
        DateTime? nowOverride = null
    )
    {
        string trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
        {
            throw new ArgumentException("API key name is required.", nameof(name));
        }

        if (trimmedName.Length > 100)
        {
            throw new ArgumentException(
                "API key name must be at most 100 characters.",
                nameof(name)
            );
        }

        string? normalizedDescription = string.IsNullOrWhiteSpace(description)
            ? null
            : description.Trim();
        if (normalizedDescription is { Length: > 500 })
        {
            throw new ArgumentException(
                "API key description must be at most 500 characters.",
                nameof(description)
            );
        }

        string normalizedScopes = ApiKeyScopes.NormalizeScopes(scopes);
        if (string.IsNullOrEmpty(normalizedScopes))
        {
            throw new ArgumentException("At least one scope is required.", nameof(scopes));
        }

        foreach (string scope in ApiKeyScopes.ParseScopes(normalizedScopes))
        {
            if (!ApiKeyScopes.ValidScopes.Contains(scope))
            {
                throw new ArgumentException($"Unknown scope '{scope}'.", nameof(scopes));
            }
        }

        DateTime now = nowOverride ?? _timeProvider.GetUtcNow().UtcDateTime;
        DateTime? normalizedExpiry = NormalizeUtc(expiresAtUtc);
        if (normalizedExpiry.HasValue && normalizedExpiry.Value <= now)
        {
            throw new ArgumentException(
                "Expiration date must be in the future.",
                nameof(expiresAtUtc)
            );
        }

        string plaintext = GeneratePlaintextKey();
        var apiKey = new ApiKey
        {
            Name = trimmedName,
            Description = normalizedDescription,
            KeyPrefix = plaintext[..Math.Min(DisplayPrefixLength, plaintext.Length)],
            KeyHash = HashKey(plaintext),
            Scopes = normalizedScopes,
            ExpiresAtUtc = normalizedExpiry,
            CreatedByUserId = string.IsNullOrWhiteSpace(createdByUserId) ? null : createdByUserId,
            IsActive = true,
        };

        return (apiKey, plaintext);
    }

    public async Task<List<ApiKey>> ListAsync(CancellationToken cancellationToken = default)
    {
        return await context
            .ApiKeys.AsNoTracking()
            .OrderByDescending(k => k.CreatedAt)
            .ThenByDescending(k => k.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> UpdateMetadataAsync(
        int id,
        string name,
        string? description,
        CancellationToken cancellationToken = default
    )
    {
        string trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
        {
            throw new ArgumentException("API key name is required.", nameof(name));
        }

        if (trimmedName.Length > 100)
        {
            throw new ArgumentException(
                "API key name must be at most 100 characters.",
                nameof(name)
            );
        }

        string? normalizedDescription = string.IsNullOrWhiteSpace(description)
            ? null
            : description.Trim();
        if (normalizedDescription is { Length: > 500 })
        {
            throw new ArgumentException(
                "API key description must be at most 500 characters.",
                nameof(description)
            );
        }

        ApiKey? apiKey = await context.ApiKeys.FirstOrDefaultAsync(
            k => k.Id == id,
            cancellationToken
        );
        if (apiKey is null)
        {
            return false;
        }

        apiKey.Name = trimmedName;
        apiKey.Description = normalizedDescription;
        await context.SaveChangesAsync(cancellationToken);

        // Invalidate so cached AuthenticationTickets pick up the updated Name claim.
        cacheInvalidator.Invalidate(apiKey.KeyHash);
        return true;
    }

    public async Task<bool> RevokeAsync(int id, CancellationToken cancellationToken = default)
    {
        ApiKey? apiKey = await context.ApiKeys.FirstOrDefaultAsync(
            k => k.Id == id,
            cancellationToken
        );
        if (apiKey is null)
        {
            return false;
        }

        if (apiKey.RevokedAtUtc is null)
        {
            apiKey.RevokedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
            apiKey.IsActive = false;
            await context.SaveChangesAsync(cancellationToken);
        }

        cacheInvalidator.Invalidate(apiKey.KeyHash);
        lastUsedTracker.Remove(id);
        return true;
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        ApiKey? apiKey = await context.ApiKeys.FirstOrDefaultAsync(
            k => k.Id == id,
            cancellationToken
        );
        if (apiKey is null)
        {
            return false;
        }

        string? keyHash = apiKey.KeyHash;
        context.ApiKeys.Remove(apiKey);
        await context.SaveChangesAsync(cancellationToken);

        cacheInvalidator.Invalidate(keyHash);
        lastUsedTracker.Remove(id);
        return true;
    }

    private static DateTime? NormalizeUtc(DateTime? value)
    {
        if (!value.HasValue)
        {
            return null;
        }

        return value.Value.Kind switch
        {
            DateTimeKind.Utc => value.Value,
            DateTimeKind.Local => value.Value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value.Value, DateTimeKind.Utc),
        };
    }
}
