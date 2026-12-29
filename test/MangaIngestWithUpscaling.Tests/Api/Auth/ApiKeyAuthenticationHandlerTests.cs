using System.Security.Claims;
using System.Text.Encodings.Web;
using MangaIngestWithUpscaling.Api.Auth;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.Auth;
using MangaIngestWithUpscaling.Shared.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Api.Auth;

public class ApiKeyAuthenticationHandlerTests
{
    private static ApplicationDbContext CreateInMemoryDbContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;
        return new ApplicationDbContext(options);
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(
        ApplicationDbContext context,
        IMemoryCache memoryCache,
        string? authorizationHeader
    )
    {
        var options = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
        options.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());

        var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(Substitute.For<ILogger>());

        var handler = new ApiKeyAuthenticationHandler(
            options,
            loggerFactory,
            UrlEncoder.Default,
            context,
            memoryCache
        );

        var scheme = new AuthenticationScheme(
            "ApiKey",
            "ApiKey",
            typeof(ApiKeyAuthenticationHandler)
        );
        var httpContext = new DefaultHttpContext();
        if (authorizationHeader is not null)
        {
            httpContext.Request.Headers["Authorization"] = authorizationHeader;
        }

        await handler.InitializeAsync(scheme, httpContext);

        return await handler.AuthenticateAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HandleAuthenticateAsync_ValidHashedKey_EmitsScopesAndCachesTicket()
    {
        var ct = TestContext.Current.CancellationToken;
        using var context = CreateInMemoryDbContext(Guid.NewGuid().ToString());
        const string plaintext = "miwu_valid_test_key_0123456789";
        string keyHash = ApiKeyService.HashKey(plaintext);

        var apiKey = new ApiKey
        {
            Id = 1,
            Name = "GPU Worker",
            KeyPrefix = plaintext[..13],
            KeyHash = keyHash,
            Scopes = ApiKeyScopes.WorkerUpscale,
            ExpiresAtUtc = null,
            IsActive = true,
        };
        context.ApiKeys.Add(apiKey);
        await context.SaveChangesAsync(ct);

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());

        var result1 = await AuthenticateAsync(context, memoryCache, $"ApiKey {plaintext}");

        Assert.True(result1.Succeeded);
        Assert.Equal("apikey:1", result1.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("GPU Worker", result1.Principal!.FindFirstValue(ClaimTypes.Name));
        Assert.Equal("1", result1.Principal!.FindFirstValue("apikey_id"));
        Assert.Equal(ApiKeyScopes.WorkerUpscale, result1.Principal!.FindFirstValue("scope"));
        // Plaintext key must never be used as a cache key or claim.
        Assert.False(memoryCache.TryGetValue($"ApiKeyAuth_{plaintext}", out _));
        Assert.True(memoryCache.TryGetValue(ApiKeyCacheInvalidator.GetCacheKey(keyHash), out _));

        // Remove key from DB to prove the second call serves from cache.
        context.ApiKeys.Remove(apiKey);
        await context.SaveChangesAsync(ct);

        var result2 = await AuthenticateAsync(context, memoryCache, $"ApiKey {plaintext}");
        Assert.True(result2.Succeeded);

        // Cache invalidation must immediately reject the key.
        var invalidator = new ApiKeyCacheInvalidator(memoryCache);
        invalidator.Invalidate(keyHash);

        var result3 = await AuthenticateAsync(context, memoryCache, $"ApiKey {plaintext}");
        Assert.False(result3.Succeeded);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HandleAuthenticateAsync_RevokedKey_Fails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var context = CreateInMemoryDbContext(Guid.NewGuid().ToString());
        const string plaintext = "miwu_revoked_key_0123456789";

        context.ApiKeys.Add(
            new ApiKey
            {
                Id = 2,
                Name = "Revoked",
                KeyPrefix = plaintext[..13],
                KeyHash = ApiKeyService.HashKey(plaintext),
                Scopes = ApiKeyScopes.WorkerUpscale,
                RevokedAtUtc = DateTime.UtcNow.AddMinutes(-1),
                IsActive = false,
            }
        );
        await context.SaveChangesAsync(ct);

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var result = await AuthenticateAsync(context, memoryCache, $"ApiKey {plaintext}");

        Assert.False(result.Succeeded);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HandleAuthenticateAsync_ExpiredKey_Fails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var context = CreateInMemoryDbContext(Guid.NewGuid().ToString());
        const string plaintext = "miwu_expired_key_0123456789";

        context.ApiKeys.Add(
            new ApiKey
            {
                Id = 3,
                Name = "Expired",
                KeyPrefix = plaintext[..13],
                KeyHash = ApiKeyService.HashKey(plaintext),
                Scopes = ApiKeyScopes.WorkerUpscale,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5),
                IsActive = true,
            }
        );
        await context.SaveChangesAsync(ct);

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var result = await AuthenticateAsync(context, memoryCache, $"ApiKey {plaintext}");

        Assert.False(result.Succeeded);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HandleAuthenticateAsync_LegacyPlaintextKeyWithoutHash_Fails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var context = CreateInMemoryDbContext(Guid.NewGuid().ToString());
        const string legacyPlaintext = "legacy-unmigrated-key";

        context.ApiKeys.Add(
            new ApiKey
            {
                Id = 4,
                Key = legacyPlaintext,
                KeyHash = null,
                IsActive = true,
            }
        );
        await context.SaveChangesAsync(ct);

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var result = await AuthenticateAsync(context, memoryCache, $"ApiKey {legacyPlaintext}");

        Assert.False(result.Succeeded);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task BackfillLegacyKeysAsync_MigratesActiveAsUnexpiringAndRevokesInactive_IsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var context = CreateInMemoryDbContext(Guid.NewGuid().ToString());

        context.Users.Add(
            new ApplicationUser
            {
                Id = "existing-user",
                UserName = "owner@example.com",
                Email = "owner@example.com",
            }
        );
        context.ApiKeys.AddRange(
            new ApiKey
            {
                Id = 10,
                Key = "legacy-active-secret-value",
                UserId = "existing-user",
                Expiration = DateTime.UtcNow.AddDays(5),
                IsActive = true,
            },
            new ApiKey
            {
                Id = 11,
                Key = "legacy-inactive-secret",
                UserId = "deleted-user",
                Expiration = DateTime.UtcNow.AddDays(30),
                IsActive = false,
            }
        );
        await context.SaveChangesAsync(ct);

        var logger = Substitute.For<ILogger>();

        int migrated = await ApiKeyMigration.BackfillLegacyKeysAsync(
            context,
            logger,
            cancellationToken: ct
        );
        Assert.Equal(2, migrated);

        ApiKey active = await context.ApiKeys.SingleAsync(k => k.Id == 10, ct);
        Assert.Null(active.Key);
        Assert.Equal(ApiKeyService.HashKey("legacy-active-secret-value"), active.KeyHash);
        Assert.Equal("legacy-activ", active.KeyPrefix);
        Assert.Equal("Migrated legacy key #10", active.Name);
        Assert.Equal(ApiKeyScopes.WorkerUpscale, active.Scopes);
        Assert.Null(active.ExpiresAtUtc);
        Assert.Null(active.RevokedAtUtc);
        Assert.Equal("existing-user", active.CreatedByUserId);

        ApiKey inactive = await context.ApiKeys.SingleAsync(k => k.Id == 11, ct);
        Assert.Null(inactive.Key);
        Assert.Equal(ApiKeyService.HashKey("legacy-inactive-secret"), inactive.KeyHash);
        Assert.Equal(ApiKeyScopes.WorkerUpscale, inactive.Scopes);
        Assert.Null(inactive.ExpiresAtUtc);
        Assert.NotNull(inactive.RevokedAtUtc);
        Assert.Null(inactive.CreatedByUserId);

        // Migrated active key authenticates cleanly using its original token.
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var authResult = await AuthenticateAsync(
            context,
            memoryCache,
            "ApiKey legacy-active-secret-value"
        );
        Assert.True(authResult.Succeeded);

        // Second run is a no-op.
        int migratedAgain = await ApiKeyMigration.BackfillLegacyKeysAsync(
            context,
            logger,
            cancellationToken: ct
        );
        Assert.Equal(0, migratedAgain);
    }
}
