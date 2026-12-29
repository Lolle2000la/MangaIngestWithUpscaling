using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Shared.Auth;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.Auth;

/// <summary>
/// Idempotently backfills legacy plaintext <c>ApiKeys</c> rows into hashed server-global keys on
/// startup. Runs in C# because SQLite has no built-in SHA-256 function.
/// </summary>
public static class ApiKeyMigration
{
    public static async Task<int> BackfillLegacyKeysAsync(
        ApplicationDbContext dbContext,
        ILogger logger,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default
    )
    {
        List<ApiKey> legacyKeys = await dbContext
            .ApiKeys.Where(k => k.Key != null && (k.KeyHash == null || k.KeyHash == ""))
            .ToListAsync(cancellationToken);

        if (legacyKeys.Count == 0)
        {
            return 0;
        }

        HashSet<string> candidateUserIds = legacyKeys
            .Where(k => !string.IsNullOrWhiteSpace(k.UserId))
            .Select(k => k.UserId!)
            .ToHashSet(StringComparer.Ordinal);

        HashSet<string> existingUserIds =
            candidateUserIds.Count > 0
                ? (
                    await dbContext
                        .Users.AsNoTracking()
                        .Where(u => candidateUserIds.Contains(u.Id))
                        .Select(u => u.Id)
                        .ToListAsync(cancellationToken)
                ).ToHashSet(StringComparer.Ordinal)
                : [];

        DateTime utcNow = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

        foreach (ApiKey row in legacyKeys)
        {
            string plaintext = row.Key!;
            row.KeyHash = ApiKeyService.HashKey(plaintext);
            // Never expose the full value of a short legacy secret as its display prefix.
            row.KeyPrefix =
                plaintext.Length <= 16 ? "legacy" : plaintext[..Math.Min(plaintext.Length / 2, 12)];
            row.Name = $"Migrated legacy key #{row.Id}";
            row.Scopes = ApiKeyScopes.WorkerUpscale;
            if (row.CreatedAt == DateTime.MinValue)
            {
                row.CreatedAt = utcNow;
            }
            // Existing active keys become unexpiring worker:upscale keys so existing remote
            // workers keep working indefinitely after the upgrade.
            row.ExpiresAtUtc = null;
            if (!row.IsActive)
            {
                row.RevokedAtUtc ??= utcNow;
            }

            row.CreatedByUserId =
                row.UserId is not null && existingUserIds.Contains(row.UserId) ? row.UserId : null;
            // Immediately wipe the legacy plaintext value from the database.
            row.Key = null;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Migrated {Count} legacy plaintext API key(s) to hashed server-global keys.",
            legacyKeys.Count
        );

        return legacyKeys.Count;
    }
}
