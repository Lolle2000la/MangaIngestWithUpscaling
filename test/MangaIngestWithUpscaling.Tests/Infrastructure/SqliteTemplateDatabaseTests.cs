using MangaIngestWithUpscaling.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>
/// Pins the SQLite test infrastructure: the in-memory schema template every schema-backed SQLite
/// test database is cloned from, and the databases touched before schema creation that must not be
/// overwritten by it. Always runs against SQLite, regardless of <c>TEST_DB_PROVIDER</c>.
/// </summary>
[Trait("Category", "Integration")]
public class SqliteTemplateDatabaseTests
{
    [Fact]
    public async Task SchemaBackedDatabases_ShareSchemaButIndependentData()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        await using TestDatabase first = TestDatabaseFactory.Create(TestDatabaseBackend.Sqlite);
        await using TestDatabase second = TestDatabaseFactory.Create(TestDatabaseBackend.Sqlite);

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

        List<string> firstTables = await ReadTablesAsync(first, ct);
        List<string> secondTables = await ReadTablesAsync(second, ct);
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

        await using TestDatabase database = TestDatabaseFactory.Create(TestDatabaseBackend.Sqlite);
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
    public async Task DatabaseTouchedBeforeSchema_IsNotOverwritten()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        await using TestDatabase database = TestDatabaseFactory.Create(TestDatabaseBackend.Sqlite);

        await using (
            ApplicationDbContext seed = await database.CreateContextAsync(ensureSchema: false, ct)
        )
        {
            await seed.Database.EnsureCreatedAsync(ct);
            await seed.Database.ExecuteSqlRawAsync("CREATE TABLE external_probe (id integer)", ct);
        }

        await using ApplicationDbContext context = await database.CreateContextAsync(ct);

        Assert.False(database.SchemaFromTemplate);
        Assert.True(await TableExistsAsync(database, "external_probe", ct));
        Assert.Equal(0, await context.Libraries.CountAsync(ct));
    }

    [Fact]
    public async Task ConcurrentTemplateCopies_AllSucceed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        TestDatabase[] databases = await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(_ =>
                    Task.Run(() => TestDatabaseFactory.Create(TestDatabaseBackend.Sqlite), ct)
                )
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
                    Assert.Contains("Libraries", await ReadTablesAsync(database, ct));
                })
            );
        }
        finally
        {
            await Task.WhenAll(databases.Select(database => database.DisposeAsync().AsTask()));
        }
    }

    private static async Task<List<string>> ReadTablesAsync(
        TestDatabase database,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name FROM sqlite_master "
            + "WHERE type = 'table' AND name NOT LIKE 'sqlite_%' "
            + "ORDER BY name";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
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
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name";
        command.Parameters.AddWithValue("name", tableName);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))! > 0;
    }
}
