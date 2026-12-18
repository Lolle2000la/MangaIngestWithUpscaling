using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Postgres;
using MangaIngestWithUpscaling.Data.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>The relational backend a test database is created on.</summary>
public enum TestDatabaseBackend
{
    Sqlite,
    Postgres,
}

/// <summary>
/// Creates isolated test databases. The backend is selected with the <c>TEST_DB_PROVIDER</c>
/// environment variable (<c>sqlite</c>, the default, or <c>postgres</c>), so the same test suite can
/// be run against both providers. PostgreSQL uses a single shared Testcontainers instance and one
/// throwaway database per <see cref="TestDatabase"/>.
/// </summary>
public static class TestDatabaseFactory
{
    private const int ContainerStartAttempts = 3;
    private const int MinimumPostgresWorkerThreads = 128;

    private static readonly object ThreadPoolHeadroomSync = new();
    private static readonly Lazy<TestDatabaseBackend> CurrentBackend = new(() =>
        ResolveBackend(Environment.GetEnvironmentVariable("TEST_DB_PROVIDER"))
    );

    // Serialises access to the shared container task. A failed start is deliberately not cached
    // (see GetPostgresContainerAsync): a plain Lazy<Task<T>> caches the faulted task, so a single
    // transient Docker/Testcontainers failure would fail every later test in the run.
    private static readonly object PostgresSync = new();
    private static Task<PostgreSqlContainer>? _postgresContainer;
    private static int _postgresThreadPoolHeadroomInitialized;

    public static TestDatabaseBackend Backend => CurrentBackend.Value;

    public static TestDatabase Create() => Create(Backend);

    /// <summary>
    /// Creates an isolated database on an explicit backend, independent of <c>TEST_DB_PROVIDER</c>.
    /// </summary>
    public static TestDatabase Create(TestDatabaseBackend backend) =>
        backend switch
        {
            TestDatabaseBackend.Sqlite => TestDatabase.CreateSqlite(),
            // Run the async startup on the thread pool: callers block on this call, and starting the
            // container from a thread with a synchronization context could deadlock.
            TestDatabaseBackend.Postgres => CreatePostgres(),
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, null),
        };

    private static TestDatabase CreatePostgres()
    {
        EnsurePostgresThreadPoolHeadroom();
        return Task.Run(async () =>
                await TestDatabase.CreatePostgresAsync(await GetPostgresContainerAsync())
            )
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>
    /// Raises the thread-pool minimum worker count once before PostgreSQL setup starts. Test classes
    /// call <see cref="Create()" /> synchronously from constructors and other test setup, blocking a
    /// worker thread while the Testcontainers/Npgsql continuations behind the Task.Run need workers to
    /// complete. With many classes starting together the pool hill-climbs slowly and stalls unrelated
    /// timer-based tests, so give PostgreSQL setup headroom up front. Existing minimums are never
    /// lowered, and the completion-port minimum is preserved for the rest of the process.
    /// </summary>
    private static void EnsurePostgresThreadPoolHeadroom()
    {
        if (Volatile.Read(ref _postgresThreadPoolHeadroomInitialized) != 0)
        {
            return;
        }

        lock (ThreadPoolHeadroomSync)
        {
            if (Volatile.Read(ref _postgresThreadPoolHeadroomInitialized) != 0)
            {
                return;
            }

            ThreadPool.GetMinThreads(out int currentWorker, out int currentIo);
            int targetWorker = Math.Max(
                currentWorker,
                Math.Max(MinimumPostgresWorkerThreads, Environment.ProcessorCount * 4)
            );
            if (targetWorker > currentWorker)
            {
                ThreadPool.SetMinThreads(targetWorker, currentIo);
            }

            Volatile.Write(ref _postgresThreadPoolHeadroomInitialized, 1);
        }
    }

    /// <summary>
    /// Maps a <c>TEST_DB_PROVIDER</c> value to a backend. Empty/whitespace selects SQLite (the
    /// default), the known aliases select their provider, and any other non-empty value throws.
    /// Silently falling back to SQLite would let a typo'd value make a PostgreSQL CI job green
    /// while skipping every PostgreSQL test.
    /// </summary>
    internal static TestDatabaseBackend ResolveBackend(string? value)
    {
        string normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized switch
        {
            "" or "sqlite" or "sqlite3" => TestDatabaseBackend.Sqlite,
            "postgres" or "postgresql" or "npgsql" => TestDatabaseBackend.Postgres,
            _ => throw new InvalidOperationException(
                $"Unknown TEST_DB_PROVIDER '{value}'. Valid values are 'sqlite', 'sqlite3', "
                    + "'postgres', 'postgresql' and 'npgsql'."
            ),
        };
    }

    private static Task<PostgreSqlContainer> GetPostgresContainerAsync()
    {
        lock (PostgresSync)
        {
            if (
                _postgresContainer is null
                || _postgresContainer.IsFaulted
                || _postgresContainer.IsCanceled
            )
            {
                _postgresContainer = StartContainerWithRetryAsync();
            }

            return _postgresContainer;
        }
    }

    private static async Task<PostgreSqlContainer> StartContainerWithRetryAsync()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await StartContainer().ConfigureAwait(false);
            }
            // Cancellation must propagate immediately instead of being retried (and slept on).
            catch (Exception ex)
                when (ex is not OperationCanceledException && attempt < ContainerStartAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2)).ConfigureAwait(false);
            }
        }
    }

    private static async Task<PostgreSqlContainer> StartContainer()
    {
        var container = new PostgreSqlBuilder("postgres:17")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .WithDatabase("postgres")
            .WithCleanUp(true)
            .Build();

        await container.StartAsync().ConfigureAwait(false);
        return container;
    }
}

/// <summary>
/// A single isolated test database. Multiple contexts can be created against it; the schema is
/// created once, with <c>EnsureCreated</c>. <see cref="Configure"/> lets a test register the same
/// context with a DI container.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly Action<DbContextOptionsBuilder> _configure;
    private readonly Func<CancellationToken, Task> _dispose;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    private TestDatabase(
        TestDatabaseBackend backend,
        string connectionString,
        Action<DbContextOptionsBuilder> configure,
        Func<CancellationToken, Task> dispose
    )
    {
        Backend = backend;
        ConnectionString = connectionString;
        _configure = configure;
        _dispose = dispose;
    }

    public TestDatabaseBackend Backend { get; }

    public string ConnectionString { get; }

    /// <summary>Applies this database's provider and migration settings to a context builder.</summary>
    public void Configure(DbContextOptionsBuilder builder) => _configure(builder);

    public DbContextOptions<ApplicationDbContext> CreateOptions()
    {
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        _configure(builder);
        return builder.Options;
    }

    public Task<ApplicationDbContext> CreateContextAsync(
        CancellationToken cancellationToken = default
    ) => CreateContextAsync(ensureSchema: true, cancellationToken);

    /// <summary>
    /// Creates a context against this database. When <paramref name="ensureSchema"/> is false the
    /// caller is responsible for creating the schema (for example by running migrations).
    /// </summary>
    public async Task<ApplicationDbContext> CreateContextAsync(
        bool ensureSchema,
        CancellationToken cancellationToken = default
    )
    {
        var context = new ApplicationDbContext(CreateOptions());
        if (ensureSchema)
        {
            await EnsureCreatedAsync(context, cancellationToken);
        }

        return context;
    }

    public ApplicationDbContext CreateContext() =>
        CreateContextAsync(CancellationToken.None).GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        await _dispose(CancellationToken.None).ConfigureAwait(false);
        _initLock.Dispose();
    }

    private async Task EnsureCreatedAsync(
        ApplicationDbContext context,
        CancellationToken cancellationToken
    )
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            await context.Database.EnsureCreatedAsync(cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    internal static TestDatabase CreateSqlite()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"file:test-{Guid.NewGuid():N}?mode=memory&cache=shared",
        }.ToString();

        var keeper = new SqliteConnection(connectionString);
        keeper.Open();

        static void Configure(DbContextOptionsBuilder builder, string cs) =>
            builder.UseSqlite(cs, sqlite =>
            {
                sqlite.MigrationsAssembly(typeof(SqliteMigrationsAssemblyMarker).Assembly.FullName);
                sqlite.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
            });

        async Task Dispose(CancellationToken token)
        {
            await keeper.DisposeAsync();
        }

        return new TestDatabase(
            TestDatabaseBackend.Sqlite,
            connectionString,
            builder => Configure(builder, connectionString),
            Dispose
        );
    }

    internal static async Task<TestDatabase> CreatePostgresAsync(PostgreSqlContainer container)
    {
        string baseConnectionString = container.GetConnectionString();
        string databaseName = $"tests_{Guid.NewGuid():N}";

        await CreateDatabaseWithRetryAsync(baseConnectionString, databaseName)
            .ConfigureAwait(false);

        string connectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = databaseName,
        }.ConnectionString;

        static void Configure(DbContextOptionsBuilder builder, string cs) =>
            builder.UseNpgsql(cs, npgsql =>
            {
                npgsql.MigrationsAssembly(
                    typeof(PostgresMigrationsAssemblyMarker).Assembly.FullName
                );
                npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
            });

        async Task Dispose(CancellationToken token)
        {
            // Best effort: a failed drop must not fail an otherwise passing test. The container is
            // ephemeral (WithCleanUp(true)), so any leftovers are reclaimed with it.
            try
            {
                await using var adminDataSource = NpgsqlDataSource.Create(baseConnectionString);
                await using var adminConnection = await adminDataSource
                    .OpenConnectionAsync(token)
                    .ConfigureAwait(false);
                await using var dropDatabase = adminConnection.CreateCommand();
                dropDatabase.CommandText =
                    $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)";
                await dropDatabase.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            catch (Exception) when (!token.IsCancellationRequested) { }
        }

        return new TestDatabase(
            TestDatabaseBackend.Postgres,
            connectionString,
            builder => Configure(builder, connectionString),
            Dispose
        );
    }

    private static async Task CreateDatabaseWithRetryAsync(
        string baseConnectionString,
        string databaseName
    )
    {
        const int maxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using var adminDataSource = NpgsqlDataSource.Create(baseConnectionString);
                await using var adminConnection = await adminDataSource
                    .OpenConnectionAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                await using var createDatabase = adminConnection.CreateCommand();
                createDatabase.CommandText = $"CREATE DATABASE \"{databaseName}\"";
                await createDatabase
                    .ExecuteNonQueryAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateDatabase)
            {
                return;
            }
            catch when (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt)).ConfigureAwait(false);
            }
        }
    }
}
