using System.Data.Common;
using System.Security.Claims;
using System.Text.Encodings.Web;
using MangaIngestWithUpscaling.Api.Auth;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.Auth;
using MangaIngestWithUpscaling.Shared.Auth;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Api.Auth;

public class ApiKeyServiceAndSecurityTests
{
    private static ApplicationDbContext CreateInMemoryDbContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApiKeyService_CrudOperations_ManageCacheAndState()
    {
        var ct = TestContext.Current.CancellationToken;
        using var context = CreateInMemoryDbContext(Guid.NewGuid().ToString());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var invalidator = new ApiKeyCacheInvalidator(cache);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var tracker = new ApiKeyLastUsedTracker(
            scopeFactory,
            Substitute.For<ILogger<ApiKeyLastUsedTracker>>()
        );
        var service = new ApiKeyService(context, invalidator, tracker);

        CreateApiKeyResult created = await service.CreateAsync(
            "Worker A",
            "Main GPU",
            [ApiKeyScopes.WorkerUpscale],
            expiresAtUtc: null,
            createdByUserId: "user-1",
            cancellationToken: ct
        );

        Assert.StartsWith("miwu_", created.PlaintextKey, StringComparison.Ordinal);
        Assert.Equal(created.PlaintextKey[..13], created.ApiKey.KeyPrefix);
        Assert.Equal(ApiKeyService.HashKey(created.PlaintextKey), created.ApiKey.KeyHash);
        Assert.Equal(ApiKeyScopes.WorkerUpscale, created.ApiKey.Scopes);

        List<ApiKey> list = await service.ListAsync(ct);
        Assert.Single(list);

        string cacheKey = ApiKeyCacheInvalidator.GetCacheKey(created.ApiKey.KeyHash!);
        cache.Set(
            cacheKey,
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("ApiKey")), "ApiKey")
        );
        long genBeforeUpdate = invalidator.GetGeneration(created.ApiKey.KeyHash!);

        bool updated = await service.UpdateMetadataAsync(
            created.ApiKey.Id,
            "Worker A Renamed",
            "Updated desc",
            ct
        );
        Assert.True(updated);
        Assert.False(cache.TryGetValue(cacheKey, out _));
        Assert.True(invalidator.GetGeneration(created.ApiKey.KeyHash!) > genBeforeUpdate);

        // Revoke invalidates cache and sets both RevokedAtUtc and IsActive = false.
        cache.Set(
            cacheKey,
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("ApiKey")), "ApiKey")
        );
        long genBeforeRevoke = invalidator.GetGeneration(created.ApiKey.KeyHash!);
        bool revoked = await service.RevokeAsync(created.ApiKey.Id, ct);
        Assert.True(revoked);
        Assert.False(cache.TryGetValue(cacheKey, out _));
        Assert.True(invalidator.GetGeneration(created.ApiKey.KeyHash!) > genBeforeRevoke);

        ApiKey persisted = await context.ApiKeys.SingleAsync(k => k.Id == created.ApiKey.Id, ct);
        Assert.NotNull(persisted.RevokedAtUtc);
        Assert.False(persisted.IsActive);

        // Delete invalidates cache and removes the row.
        cache.Set(
            cacheKey,
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("ApiKey")), "ApiKey")
        );
        bool deleted = await service.DeleteAsync(created.ApiKey.Id, ct);
        Assert.True(deleted);
        Assert.False(cache.TryGetValue(cacheKey, out _));
        Assert.Empty(await service.ListAsync(ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HandleAuthenticateAsync_InactiveKeyWithoutRevokedAtUtc_Fails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var context = CreateInMemoryDbContext(Guid.NewGuid().ToString());
        const string plaintext = "miwu_inactive_flag_key_0123456789";

        context.ApiKeys.Add(
            new ApiKey
            {
                Id = 99,
                Name = "Inactive Flag",
                KeyPrefix = plaintext[..13],
                KeyHash = ApiKeyService.HashKey(plaintext),
                Scopes = ApiKeyScopes.WorkerUpscale,
                RevokedAtUtc = null,
                IsActive = false,
            }
        );
        await context.SaveChangesAsync(ct);

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var invalidator = new ApiKeyCacheInvalidator(memoryCache);
        var options = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
        options.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());
        var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(Substitute.For<ILogger>());

        var handler = new ApiKeyAuthenticationHandler(
            options,
            loggerFactory,
            UrlEncoder.Default,
            context,
            memoryCache,
            invalidator
        );
        var scheme = new AuthenticationScheme(
            "ApiKey",
            "ApiKey",
            typeof(ApiKeyAuthenticationHandler)
        );
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers["Authorization"] = $"ApiKey {plaintext}";
        await handler.InitializeAsync(scheme, httpContext);

        AuthenticateResult result = await handler.AuthenticateAsync();
        Assert.False(result.Succeeded);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApiKeyCacheInvalidator_GenerationIncrementsOnEachInvalidation()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var invalidator = new ApiKeyCacheInvalidator(cache);
        const string hash = "abcdef123456";

        long g0 = invalidator.GetGeneration(hash);
        invalidator.Invalidate(hash);
        long g1 = invalidator.GetGeneration(hash);
        invalidator.Invalidate(hash);
        long g2 = invalidator.GetGeneration(hash);

        Assert.Equal(0, g0);
        Assert.Equal(1, g1);
        Assert.Equal(2, g2);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApiKeyLastUsedTracker_ThrottlesWritesAndAllowsRetryAfterFailure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase testDb = TestDatabaseFactory.Create();
        int apiKeyId;
        await using (
            ApplicationDbContext seed = await testDb.CreateContextAsync(ensureSchema: true, ct)
        )
        {
            var key = new ApiKey
            {
                Name = "Tracker Key",
                KeyPrefix = "miwu_tracker_",
                KeyHash = ApiKeyService.HashKey("miwu_tracker_secret_0123456789"),
                Scopes = ApiKeyScopes.WorkerUpscale,
                IsActive = true,
            };
            seed.ApiKeys.Add(key);
            await seed.SaveChangesAsync(ct);
            apiKeyId = key.Id;
        }

        var services = new ServiceCollection();
        services.AddScoped<ApplicationDbContext>(_ =>
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>();
            DatabaseSetup.UseDatabaseProvider(
                options,
                testDb.Backend == TestDatabaseBackend.Postgres
                    ? DatabaseProvider.Postgres
                    : DatabaseProvider.Sqlite,
                testDb.ConnectionString,
                testDb.Backend == TestDatabaseBackend.Postgres
                    ? "MangaIngestWithUpscaling.Data.Postgres"
                    : "MangaIngestWithUpscaling.Data.Sqlite"
            );
            return new ApplicationDbContext(options.Options);
        });
        await using ServiceProvider sp = services.BuildServiceProvider();
        var tracker = new ApiKeyLastUsedTracker(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<ILogger<ApiKeyLastUsedTracker>>()
        );

        DateTime t0 = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(await tracker.RecordUseAsync(apiKeyId, t0, ct));
        // Within 5-minute window: throttled.
        Assert.False(await tracker.RecordUseAsync(apiKeyId, t0.AddMinutes(2), ct));
        // After 5 minutes: persisted again.
        Assert.True(await tracker.RecordUseAsync(apiKeyId, t0.AddMinutes(6), ct));
        // Remove clears the throttle window.
        tracker.Remove(apiKeyId);
        Assert.True(await tracker.RecordUseAsync(apiKeyId, t0.AddMinutes(7), ct));

        await using ApplicationDbContext verify = await testDb.CreateContextAsync(
            ensureSchema: true,
            ct
        );
        ApiKey updated = await verify.ApiKeys.SingleAsync(k => k.Id == apiKeyId, ct);
        Assert.NotNull(updated.LastUsedAtUtc);

        // A transient DB failure must restore the previous window so the next attempt can retry.
        int failureAttempts = 0;
        var failingServices = new ServiceCollection();
        failingServices.AddScoped<ApplicationDbContext>(_ =>
        {
            failureAttempts++;
            throw new InvalidOperationException("Simulated DB outage");
        });
        await using ServiceProvider failingSp = failingServices.BuildServiceProvider();
        var failingTracker = new ApiKeyLastUsedTracker(
            failingSp.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<ILogger<ApiKeyLastUsedTracker>>()
        );
        Assert.False(await failingTracker.RecordUseAsync(apiKeyId, t0, ct));
        Assert.False(await failingTracker.RecordUseAsync(apiKeyId, t0.AddSeconds(1), ct));
        Assert.Equal(2, failureAttempts);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HandleAuthenticateAsync_InvalidatedDuringDbQuery_DoesNotPopulateCache()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase testDb = TestDatabaseFactory.Create();
        const string plaintext = "miwu_race_test_secret_0123456789";
        string keyHash = ApiKeyService.HashKey(plaintext);

        await using (
            ApplicationDbContext seed = await testDb.CreateContextAsync(ensureSchema: true, ct)
        )
        {
            seed.ApiKeys.Add(
                new ApiKey
                {
                    Name = "Race Key",
                    KeyPrefix = plaintext[..13],
                    KeyHash = keyHash,
                    Scopes = ApiKeyScopes.WorkerUpscale,
                    IsActive = true,
                }
            );
            await seed.SaveChangesAsync(ct);
        }

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var invalidator = new ApiKeyCacheInvalidator(memoryCache);
        var interceptor = new InvalidateOnSelectInterceptor(invalidator, keyHash);

        var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>().AddInterceptors(
            interceptor
        );
        DatabaseSetup.UseDatabaseProvider(
            optionsBuilder,
            testDb.Backend == TestDatabaseBackend.Postgres
                ? DatabaseProvider.Postgres
                : DatabaseProvider.Sqlite,
            testDb.ConnectionString,
            testDb.Backend == TestDatabaseBackend.Postgres
                ? "MangaIngestWithUpscaling.Data.Postgres"
                : "MangaIngestWithUpscaling.Data.Sqlite"
        );
        await using var context = new ApplicationDbContext(optionsBuilder.Options);

        var schemeOptions = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
        schemeOptions.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());
        var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(Substitute.For<ILogger>());

        var handler = new ApiKeyAuthenticationHandler(
            schemeOptions,
            loggerFactory,
            UrlEncoder.Default,
            context,
            memoryCache,
            invalidator
        );
        var scheme = new AuthenticationScheme(
            "ApiKey",
            "ApiKey",
            typeof(ApiKeyAuthenticationHandler)
        );
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers["Authorization"] = $"ApiKey {plaintext}";
        await handler.InitializeAsync(scheme, httpContext);

        AuthenticateResult result = await handler.AuthenticateAsync();

        Assert.True(result.Succeeded);
        Assert.True(interceptor.Invalidated);
        Assert.False(memoryCache.TryGetValue(ApiKeyCacheInvalidator.GetCacheKey(keyHash), out _));
    }

    private sealed class InvalidateOnSelectInterceptor(
        ApiKeyCacheInvalidator invalidator,
        string keyHash
    ) : DbCommandInterceptor
    {
        public bool Invalidated { get; private set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            if (!Invalidated && command.CommandText.Contains("ApiKeys", StringComparison.Ordinal))
            {
                Invalidated = true;
                invalidator.Invalidate(keyHash);
            }

            return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WorkerUpscalePolicy_RejectsKeyWithoutRequiredScope()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(options =>
        {
            options.AddPolicy(ApiKeyPolicies.WorkerUpscale, policy =>
                policy
                    .AddAuthenticationSchemes("ApiKey")
                    .RequireAuthenticatedUser()
                    .RequireClaim("scope", ApiKeyScopes.WorkerUpscale)
            );
        });
        await using ServiceProvider sp = services.BuildServiceProvider();
        var authService = sp.GetRequiredService<IAuthorizationService>();

        var missingScopePrincipal = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("scope", "other:scope")], "ApiKey")
        );
        var validScopePrincipal = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("scope", ApiKeyScopes.WorkerUpscale)], "ApiKey")
        );

        AuthorizationResult denied = await authService.AuthorizeAsync(
            missingScopePrincipal,
            ApiKeyPolicies.WorkerUpscale
        );
        AuthorizationResult allowed = await authService.AuthorizeAsync(
            validScopePrincipal,
            ApiKeyPolicies.WorkerUpscale
        );

        Assert.False(denied.Succeeded);
        Assert.True(allowed.Succeeded);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("/", true)]
    [InlineData("/tasks?tab=1", true)]
    [InlineData("/settings/api-keys", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("//evil.com", false)]
    [InlineData("/\\evil.com", false)]
    [InlineData("/\t/evil.com", false)]
    [InlineData("/\n/evil.com", false)]
    [InlineData("/tasks\r\nX-Injected: 1", false)]
    [InlineData("https://evil.com", false)]
    public void ReturnUrlValidator_IsSafeLocalReturnUrl_ValidatesStrictly(
        string? input,
        bool expected
    )
    {
        Assert.Equal(expected, ReturnUrlValidator.IsSafeLocalReturnUrl(input));
        Assert.Equal(expected ? input : "/", ReturnUrlValidator.NormalizeOrDefault(input));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RotateAsync_SupportsCloneOnly_GraceExpiry_AndImmediateRevoke()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var context = CreateInMemoryDbContext(Guid.NewGuid().ToString());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var invalidator = new ApiKeyCacheInvalidator(cache);
        var tracker = new ApiKeyLastUsedTracker(
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<ApiKeyLastUsedTracker>>()
        );
        var service = new ApiKeyService(context, invalidator, tracker, clock);

        CreateApiKeyResult source = await service.CreateAsync(
            "GPU Worker",
            "Main worker",
            [ApiKeyScopes.WorkerUpscale],
            expiresAtUtc: null,
            createdByUserId: null,
            ct
        );

        long genBefore = invalidator.GetGeneration(source.ApiKey.KeyHash!);
        string cacheKey = $"ApiKeyAuth_{source.ApiKey.KeyHash}";
        cache.Set(cacheKey, "cached-ticket");

        // 1. Clone only leaves source active, unexpiring, and cached.
        CreateApiKeyResult cloned = await service.RotateAsync(
            source.ApiKey.Id,
            "GPU Worker Clone",
            "Cloned key",
            [ApiKeyScopes.WorkerUpscale],
            expiresAtUtc: null,
            ApiKeyRotationMode.None,
            sourceExpiresAtUtc: null,
            createdByUserId: null,
            ct
        );
        Assert.NotEqual(source.ApiKey.Id, cloned.ApiKey.Id);
        Assert.NotEqual(source.ApiKey.KeyHash, cloned.ApiKey.KeyHash);
        Assert.NotEqual(source.PlaintextKey, cloned.PlaintextKey);
        Assert.Equal("GPU Worker Clone", cloned.ApiKey.Name);
        Assert.Equal("Cloned key", cloned.ApiKey.Description);
        Assert.Equal(ApiKeyScopes.WorkerUpscale, cloned.ApiKey.Scopes);
        Assert.Null((await context.ApiKeys.FindAsync([source.ApiKey.Id], ct))!.ExpiresAtUtc);
        Assert.Equal(genBefore, invalidator.GetGeneration(source.ApiKey.KeyHash!));
        Assert.True(cache.TryGetValue(cacheKey, out _));

        // 2. Grace-period expiry sets/updates ExpiresAtUtc on source and evicts cache.
        DateTime grace24h = clock.GetUtcNow().UtcDateTime.AddHours(24);
        await service.RotateAsync(
            source.ApiKey.Id,
            "GPU Worker Rolled",
            "With grace",
            [ApiKeyScopes.WorkerUpscale],
            expiresAtUtc: null,
            ApiKeyRotationMode.SetSourceExpiry,
            sourceExpiresAtUtc: grace24h,
            createdByUserId: null,
            ct
        );
        ApiKey updatedSource = (await context.ApiKeys.FindAsync([source.ApiKey.Id], ct))!;
        Assert.Equal(grace24h, updatedSource.ExpiresAtUtc);
        Assert.Null(updatedSource.RevokedAtUtc);
        Assert.True(invalidator.GetGeneration(source.ApiKey.KeyHash!) > genBefore);
        Assert.False(cache.TryGetValue(cacheKey, out _));

        // 3. Invalid enum / null / equal / past grace expiry are rejected without persisting or staging.
        int countBeforeFailures = await context.ApiKeys.CountAsync(ct);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.RotateAsync(
                source.ApiKey.Id,
                "Invalid Mode",
                null,
                [ApiKeyScopes.WorkerUpscale],
                null,
                (ApiKeyRotationMode)99,
                null,
                null,
                ct
            )
        );
        Assert.DoesNotContain(
            context.ChangeTracker.Entries<ApiKey>(),
            e => e.State == EntityState.Added
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RotateAsync(
                source.ApiKey.Id,
                "Should Fail Null",
                null,
                [ApiKeyScopes.WorkerUpscale],
                null,
                ApiKeyRotationMode.SetSourceExpiry,
                sourceExpiresAtUtc: null,
                createdByUserId: null,
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RotateAsync(
                source.ApiKey.Id,
                "Should Fail Now",
                null,
                [ApiKeyScopes.WorkerUpscale],
                null,
                ApiKeyRotationMode.SetSourceExpiry,
                sourceExpiresAtUtc: clock.GetUtcNow().UtcDateTime,
                createdByUserId: null,
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RotateAsync(
                source.ApiKey.Id,
                "Should Fail Past",
                null,
                [ApiKeyScopes.WorkerUpscale],
                null,
                ApiKeyRotationMode.SetSourceExpiry,
                sourceExpiresAtUtc: clock.GetUtcNow().UtcDateTime.AddMinutes(-5),
                createdByUserId: null,
                ct
            )
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RotateAsync(
                999999,
                "Missing Source",
                null,
                [ApiKeyScopes.WorkerUpscale],
                null,
                ApiKeyRotationMode.None,
                null,
                null,
                ct
            )
        );
        Assert.Equal(countBeforeFailures, await context.ApiKeys.CountAsync(ct));

        // 4. Expired source key cannot be resurrected via SetSourceExpiry.
        CreateApiKeyResult expSoon = await service.CreateAsync(
            "Expiring Key",
            null,
            [ApiKeyScopes.WorkerUpscale],
            expiresAtUtc: clock.GetUtcNow().UtcDateTime.AddMinutes(1),
            createdByUserId: null,
            ct
        );
        expSoon.ApiKey.ExpiresAtUtc = clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        await context.SaveChangesAsync(ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RotateAsync(
                expSoon.ApiKey.Id,
                "No Resurrect",
                null,
                [ApiKeyScopes.WorkerUpscale],
                null,
                ApiKeyRotationMode.SetSourceExpiry,
                sourceExpiresAtUtc: clock.GetUtcNow().UtcDateTime.AddHours(24),
                createdByUserId: null,
                ct
            )
        );

        // 5. Immediate revoke revokes source, bumps cache generation, and evicts cache.
        cache.Set(cacheKey, "cached-ticket-2");
        long genBeforeRevoke = invalidator.GetGeneration(source.ApiKey.KeyHash!);
        await service.RotateAsync(
            source.ApiKey.Id,
            "GPU Worker Final",
            null,
            [ApiKeyScopes.WorkerUpscale],
            expiresAtUtc: null,
            ApiKeyRotationMode.RevokeImmediately,
            sourceExpiresAtUtc: null,
            createdByUserId: null,
            ct
        );
        ApiKey revokedSource = (await context.ApiKeys.FindAsync([source.ApiKey.Id], ct))!;
        Assert.NotNull(revokedSource.RevokedAtUtc);
        Assert.False(revokedSource.IsActive);
        Assert.True(invalidator.GetGeneration(source.ApiKey.KeyHash!) > genBeforeRevoke);
        Assert.False(cache.TryGetValue(cacheKey, out _));

        // 6. Rotating an already-revoked key fails.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RotateAsync(
                source.ApiKey.Id,
                "Should Fail 2",
                null,
                [ApiKeyScopes.WorkerUpscale],
                null,
                ApiKeyRotationMode.RevokeImmediately,
                null,
                null,
                ct
            )
        );
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
