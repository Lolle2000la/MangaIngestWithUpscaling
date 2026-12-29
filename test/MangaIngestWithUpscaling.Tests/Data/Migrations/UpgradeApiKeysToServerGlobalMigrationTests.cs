using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.Auth;
using MangaIngestWithUpscaling.Shared.Auth;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Data.Migrations;

/// <summary>
/// Verifies that <c>UpgradeApiKeysToServerGlobal</c> preserves existing legacy <c>ApiKeys</c> rows
/// and that <see cref="ApiKeyMigration.BackfillLegacyKeysAsync"/> migrates them safely on both
/// SQLite and PostgreSQL.
/// </summary>
public class UpgradeApiKeysToServerGlobalMigrationTests
{
    private const string PreviousSqliteMigration =
        "20261229104937_SplitChapterPagesAndAddPerceptualHash";
    private const string PreviousPostgresMigration =
        "20261229104942_SplitChapterPagesAndAddPerceptualHash";

    [Fact]
    public async Task MigrateAndBackfill_ConvertsLegacyKeysSafelyAndIsIdempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase testDb = TestDatabaseFactory.Create();
        await using ApplicationDbContext context = await testDb.CreateContextAsync(
            ensureSchema: false,
            ct
        );

        bool isPostgres = context.Database.IsNpgsql();
        string previousMigration = isPostgres ? PreviousPostgresMigration : PreviousSqliteMigration;
        IMigrator migrator = context.GetService<IMigrator>();

        // Move to the migration immediately before UpgradeApiKeysToServerGlobal.
        await migrator.MigrateAsync(previousMigration, ct);

        await using (
            ApplicationDbContext seed = await testDb.CreateContextAsync(ensureSchema: false, ct)
        )
        {
            seed.Users.AddRange(
                new ApplicationUser
                {
                    Id = "user-alive",
                    UserName = "alive@example.com",
                    NormalizedUserName = "ALIVE@EXAMPLE.COM",
                    Email = "alive@example.com",
                    NormalizedEmail = "ALIVE@EXAMPLE.COM",
                },
                new ApplicationUser
                {
                    Id = "user-temp",
                    UserName = "temp@example.com",
                    NormalizedUserName = "TEMP@EXAMPLE.COM",
                    Email = "temp@example.com",
                    NormalizedEmail = "TEMP@EXAMPLE.COM",
                }
            );
            await seed.SaveChangesAsync(ct);

            DbConnection connection = seed.Database.GetDbConnection();
            await connection.OpenAsync(ct);
            await using DbCommand cmd = connection.CreateCommand();
            string boolTrue = isPostgres ? "true" : "1";
            string boolFalse = isPostgres ? "false" : "0";
            string expirySql = isPostgres ? "'2027-01-01T00:00:00Z'" : "'2027-01-01 00:00:00'";
            cmd.CommandText = $"""
                INSERT INTO "ApiKeys" ("Key", "UserId", "Expiration", "IsActive")
                VALUES ('active-legacy-secret-key-value-123', 'user-alive', {expirySql}, {boolTrue});
                INSERT INTO "ApiKeys" ("Key", "UserId", "Expiration", "IsActive")
                VALUES ('inactive-legacy-secret-key-456', 'user-alive', {expirySql}, {boolFalse});
                INSERT INTO "ApiKeys" ("Key", "UserId", "Expiration", "IsActive")
                VALUES ('shortsecret', 'user-temp', NULL, {boolTrue});
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Migrate forward to latest (UpgradeApiKeysToServerGlobal).
        await migrator.MigrateAsync(targetMigration: null, ct);

        // Simulate a legacy row whose referenced user was deleted before backfill runs.
        await using (
            ApplicationDbContext beforeBackfill = await testDb.CreateContextAsync(
                ensureSchema: false,
                ct
            )
        )
        {
            ApplicationUser tempUser = await beforeBackfill.Users.SingleAsync(
                u => u.Id == "user-temp",
                ct
            );
            beforeBackfill.Users.Remove(tempUser);
            await beforeBackfill.SaveChangesAsync(ct);
        }

        var logger = Substitute.For<ILogger>();
        await using (
            ApplicationDbContext backfill = await testDb.CreateContextAsync(ensureSchema: false, ct)
        )
        {
            int migrated = await ApiKeyMigration.BackfillLegacyKeysAsync(
                backfill,
                logger,
                cancellationToken: ct
            );
            Assert.Equal(3, migrated);

            // Second run must be a no-op.
            int migratedAgain = await ApiKeyMigration.BackfillLegacyKeysAsync(
                backfill,
                logger,
                cancellationToken: ct
            );
            Assert.Equal(0, migratedAgain);
        }

        await using ApplicationDbContext verify = await testDb.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        List<ApiKey> rows = await verify.ApiKeys.AsNoTracking().OrderBy(k => k.Id).ToListAsync(ct);
        Assert.Equal(3, rows.Count);

        ApiKey active = rows.Single(k =>
            k.KeyHash == ApiKeyService.HashKey("active-legacy-secret-key-value-123")
        );
        Assert.Null(active.Key);
        Assert.Null(active.ExpiresAtUtc);
        Assert.Null(active.RevokedAtUtc);
        Assert.Equal(ApiKeyScopes.WorkerUpscale, active.Scopes);
        Assert.Equal("user-alive", active.CreatedByUserId);
        Assert.NotEqual(DateTime.MinValue, active.CreatedAt);
        Assert.NotEqual("active-legacy-secret-key-value-123", active.KeyPrefix);

        ApiKey inactive = rows.Single(k =>
            k.KeyHash == ApiKeyService.HashKey("inactive-legacy-secret-key-456")
        );
        Assert.Null(inactive.Key);
        Assert.Null(inactive.ExpiresAtUtc);
        Assert.NotNull(inactive.RevokedAtUtc);
        Assert.Equal(ApiKeyScopes.WorkerUpscale, inactive.Scopes);
        Assert.Equal("user-alive", inactive.CreatedByUserId);
        Assert.NotEqual(DateTime.MinValue, inactive.CreatedAt);

        ApiKey shortKey = rows.Single(k => k.KeyHash == ApiKeyService.HashKey("shortsecret"));
        Assert.Null(shortKey.Key);
        Assert.Null(shortKey.ExpiresAtUtc);
        Assert.Null(shortKey.RevokedAtUtc);
        Assert.Equal("legacy", shortKey.KeyPrefix);
        Assert.NotEqual("shortsecret", shortKey.KeyPrefix);
        Assert.Null(shortKey.CreatedByUserId);
        Assert.NotEqual(DateTime.MinValue, shortKey.CreatedAt);
    }
}
