using MangaIngestWithUpscaling.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>
/// Pins the PostgreSQL test infrastructure: the throwaway container settings, the schema template
/// every schema-backed test database is cloned from, and the empty-database paths that must not
/// inherit that template.
/// </summary>
[Trait("Category", "Integration")]
public class PostgresTemplateDatabaseTests
{
    private const string SkipReason =
        "Set TEST_DB_PROVIDER=postgres to exercise the PostgreSQL template database (Docker required).";

    [Fact]
    public async Task SchemaBackedDatabases_ShareSchemaButIndependentData()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase first = TestDatabaseFactory.Create();
        await using TestDatabase second = TestDatabaseFactory.Create();

        await using (ApplicationDbContext firstContext = await first.CreateContextAsync(ct))
        {
            Assert.Equal(0, await firstContext.Libraries.CountAsync(ct));
        }

        await using (ApplicationDbContext secondContext = await second.CreateContextAsync(ct))
        {
            Assert.Equal(0, await secondContext.Libraries.CountAsync(ct));
        }

        Assert.True(first.SchemaFromTemplate);
        Assert.True(second.SchemaFromTemplate);

        List<string> firstTables = await ReadPublicTablesAsync(first, ct);
        List<string> secondTables = await ReadPublicTablesAsync(second, ct);
        Assert.NotEmpty(firstTables);
        Assert.Equal(firstTables, secondTables);

        await using (ApplicationDbContext firstContext = await first.CreateContextAsync(ct))
        {
            await firstContext.Database.ExecuteSqlRawAsync(
                "CREATE TABLE independence_probe (id integer)",
                ct
            );
        }

        Assert.True(await TableExistsAsync(first, "independence_probe", ct));
        Assert.False(await TableExistsAsync(second, "independence_probe", ct));
    }

    [Fact]
    public async Task ExtraConfiguredContext_ClonesTemplateAndInvokesInterceptor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase database = TestDatabaseFactory.Create();
        int bumps = 0;
        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(() =>
            Interlocked.Increment(ref bumps)
        )
        {
            Enabled = true,
        };

        await using ApplicationDbContext context = database.CreateContext(builder =>
            builder.AddInterceptors(interceptor)
        );

        Assert.True(database.SchemaFromTemplate);
        Assert.Equal(0, await context.Libraries.CountAsync(ct));
        Assert.Equal(1, interceptor.TriggerCount);
        Assert.Equal(1, Volatile.Read(ref bumps));
    }

    [Fact]
    public async Task EmptyDatabase_StaysEmptyUntilMigrated()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext context = await database.CreateContextAsync(
            ensureSchema: false,
            ct
        );

        Assert.False(database.SchemaFromTemplate);
        Assert.Empty(await ReadPublicTablesAsync(database, ct));

        await context.Database.MigrateAsync(ct);

        Assert.Empty(await context.Database.GetPendingMigrationsAsync(ct));
        List<string> tables = await ReadPublicTablesAsync(database, ct);
        Assert.NotEmpty(tables);
        Assert.Contains("Libraries", tables);
    }

    [Fact]
    public async Task SchemaFallback_CreatesSchemaWhenDatabaseWasProvisionedEmpty()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase database = TestDatabaseFactory.Create();

        // Reading the connection string (as migration and startup tests do) provisions an empty
        // database before any schema-backed context exists.
        _ = database.ConnectionString;

        Assert.Empty(await ReadPublicTablesAsync(database, ct));

        await using ApplicationDbContext context = await database.CreateContextAsync(ct);

        Assert.False(database.SchemaFromTemplate);
        Assert.Equal(0, await context.Libraries.CountAsync(ct));
        Assert.Contains("Libraries", await ReadPublicTablesAsync(database, ct));
    }

    [Fact]
    public async Task ConcurrentTemplateCopies_AllSucceed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        TestDatabase[] databases = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => Task.Run(() => TestDatabaseFactory.Create(), ct))
        );
        try
        {
            await Task.WhenAll(
                databases.Select(async database =>
                {
                    await using ApplicationDbContext context = await database.CreateContextAsync(
                        ct
                    );
                    Assert.True(database.SchemaFromTemplate);
                    Assert.Equal(0, await context.Libraries.CountAsync(ct));
                    Assert.Contains("Libraries", await ReadPublicTablesAsync(database, ct));
                })
            );
        }
        finally
        {
            await Task.WhenAll(databases.Select(database => database.DisposeAsync().AsTask()));
        }
    }

    [Fact]
    public async Task Container_UsesThrowawayDurabilityAndRaisedConnectionLimit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase database = TestDatabaseFactory.Create();

        Assert.Equal("off", await ShowSettingAsync(database, "fsync", ct));
        Assert.Equal("off", await ShowSettingAsync(database, "synchronous_commit", ct));
        Assert.Equal("off", await ShowSettingAsync(database, "full_page_writes", ct));
        Assert.Equal("500", await ShowSettingAsync(database, "max_connections", ct));
    }

    private static async Task<List<string>> ReadPublicTablesAsync(
        TestDatabase database,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT table_name FROM information_schema.tables "
            + "WHERE table_schema = 'public' AND table_type = 'BASE TABLE' "
            + "ORDER BY table_name";
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        var tables = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static async Task<bool> TableExistsAsync(
        TestDatabase database,
        string tableName,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT to_regclass(@name) IS NOT NULL";
        command.Parameters.AddWithValue("name", $"public.{tableName}");
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<string> ShowSettingAsync(
        TestDatabase database,
        string setting,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SHOW {setting}";
        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
