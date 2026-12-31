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
/// be run against both providers. PostgreSQL uses a single shared Testcontainers instance started
/// with throwaway durability settings and one throwaway database per <see cref="TestDatabase"/>.
/// Schema-backed databases are cloned from a template built once per container instead of
/// running <c>EnsureCreated</c> for every test; databases that run migrations still get a blank
/// database so the migration path sees an empty schema.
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
    // (see GetPostgresServerAsync): a plain Lazy<Task<T>> caches the faulted task, so a single
    // transient Docker/Testcontainers failure would fail every later test in the run.
    private static readonly object PostgresSync = new();
    private static Task<PostgresTestServer>? _postgresServer;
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
                TestDatabase.CreatePostgres(await GetPostgresServerAsync().ConfigureAwait(false))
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

    private static Task<PostgresTestServer> GetPostgresServerAsync()
    {
        lock (PostgresSync)
        {
            if (_postgresServer is null || _postgresServer.IsFaulted || _postgresServer.IsCanceled)
            {
                _postgresServer = StartServerWithRetryAsync();
            }

            return _postgresServer;
        }
    }

    private static async Task<PostgresTestServer> StartServerWithRetryAsync()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await StartServer().ConfigureAwait(false);
            }
            // Cancellation must propagate immediately instead of being retried (and slept on).
            catch (Exception ex)
                when (ex is not OperationCanceledException && attempt < ContainerStartAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2)).ConfigureAwait(false);
            }
        }
    }

    private static async Task<PostgresTestServer> StartServer()
    {
        var container = new PostgreSqlBuilder("postgres:19")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .WithDatabase("postgres")
            .WithCleanUp(true)
            // The container is discarded after the run; fsync/synchronous_commit/full_page_writes
            // dominate the commit cost of the hundreds of schema and migration operations. The
            // suite also opens many databases and pooled contexts in parallel.
            .WithCommand(
                "-c",
                "fsync=off",
                "-c",
                "synchronous_commit=off",
                "-c",
                "full_page_writes=off",
                "-c",
                "max_connections=500"
            )
            .Build();

        await container.StartAsync().ConfigureAwait(false);
        NpgsqlDataSource? adminDataSource = null;
        try
        {
            string baseConnectionString = container.GetConnectionString();
            adminDataSource = NpgsqlDataSource.Create(baseConnectionString);
            await PostgresTemplateDatabase
                .EnsureCreatedAsync(baseConnectionString, adminDataSource)
                .ConfigureAwait(false);
            return new PostgresTestServer(container, baseConnectionString, adminDataSource);
        }
        catch
        {
            // Never leak a container whose template could not be built; the retry starts a fresh
            // one. The admin data source is owned by the server record, so dispose it here too.
            if (adminDataSource is not null)
            {
                await adminDataSource.DisposeAsync().ConfigureAwait(false);
            }

            await container.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>
/// The shared PostgreSQL container and its admin data source. The data source lives as long as the
/// process (like the container itself) and is shared by template setup, per-test database creation
/// and drops, so those paths do not build a fresh connection pool for every attempt.
/// </summary>
internal sealed record PostgresTestServer(
    PostgreSqlContainer Container,
    string BaseConnectionString,
    NpgsqlDataSource AdminDataSource
);

/// <summary>
/// Builds the per-container schema template that schema-backed PostgreSQL test databases are cloned
/// from. Creating the schema once here instead of once per test removes the schema DDL cost from
/// every PostgreSQL test; empty-database paths (migrations, application startup) create a plain
/// database instead so they still see a blank schema.
/// </summary>
internal static class PostgresTemplateDatabase
{
    internal const string Name = "tests_template";

    internal static async Task EnsureCreatedAsync(
        string baseConnectionString,
        NpgsqlDataSource adminDataSource
    )
    {
        await CreateTemplateDatabaseAsync(adminDataSource).ConfigureAwait(false);

        // The template context gets its own password-bearing connection string: Npgsql redacts the
        // password from NpgsqlDataSource.ConnectionString.
        string templateConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = Name,
            // Pooling would keep an idle session attached, and PostgreSQL refuses CREATE DATABASE
            // ... TEMPLATE while any session is connected to the template.
            Pooling = false,
        }.ConnectionString;

        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        ConfigureContextOptions(builder, templateConnectionString);
        await using (var context = new ApplicationDbContext(builder.Options))
        {
            await context.Database.EnsureCreatedAsync(CancellationToken.None).ConfigureAwait(false);
        }

        NpgsqlConnection.ClearAllPools();

        await using var adminConnection = await adminDataSource
            .OpenConnectionAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await using var alter = adminConnection.CreateCommand();
        alter.CommandText =
            $"ALTER DATABASE \"{Name}\" WITH IS_TEMPLATE true ALLOW_CONNECTIONS false";
        await alter.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    internal static void ConfigureContextOptions(
        DbContextOptionsBuilder builder,
        string connectionString
    ) => builder.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(typeof(PostgresMigrationsAssemblyMarker).Assembly.FullName);
            npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
        });

    private static async Task CreateTemplateDatabaseAsync(NpgsqlDataSource adminDataSource)
    {
        await using var adminConnection = await adminDataSource
            .OpenConnectionAsync(CancellationToken.None)
            .ConfigureAwait(false);

        await using (var create = adminConnection.CreateCommand())
        {
            create.CommandText = $"CREATE DATABASE \"{Name}\"";
            try
            {
                await create.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateDatabase)
            {
                // A template left behind by a failed earlier attempt cannot be replaced in place.
            }
        }

        await using (var unmark = adminConnection.CreateCommand())
        {
            unmark.CommandText =
                $"UPDATE pg_database SET datistemplate = false WHERE datname = '{Name}'";
            await unmark.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await using (var drop = adminConnection.CreateCommand())
        {
            drop.CommandText = $"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)";
            await drop.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await using (var recreate = adminConnection.CreateCommand())
        {
            recreate.CommandText = $"CREATE DATABASE \"{Name}\"";
            await recreate.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// A single isolated test database. Multiple contexts can be created against it. On PostgreSQL the
/// database is created lazily: schema-backed contexts clone the template database, while paths that
/// only read the connection string or build options get an empty database. SQLite creates its
/// in-memory database eagerly. <see cref="Configure"/> lets a test register the same context with a
/// DI container.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly Action<DbContextOptionsBuilder> _configure;
    private readonly Func<CancellationToken, Task> _dispose;
    private readonly Func<bool, CancellationToken, Task<bool>>? _provisionPostgres;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly string _connectionString;
    private bool _initialized;
    private int _databaseProvisioned;
    private int _disposed;

    private TestDatabase(
        TestDatabaseBackend backend,
        string connectionString,
        Action<DbContextOptionsBuilder> configure,
        Func<CancellationToken, Task> dispose,
        Func<bool, CancellationToken, Task<bool>>? provisionPostgres = null
    )
    {
        Backend = backend;
        _connectionString = connectionString;
        _configure = configure;
        _dispose = dispose;
        _provisionPostgres = provisionPostgres;
    }

    public TestDatabaseBackend Backend { get; }

    /// <summary>
    /// True when this database's schema was cloned from the shared template database. Stays false for
    /// SQLite, for empty provisioning, and when the schema came from the <c>EnsureCreated</c>
    /// fallback.
    /// </summary>
    internal bool SchemaFromTemplate { get; private set; }

    public string ConnectionString
    {
        get
        {
            EnsureDatabaseProvisionedSync(wantsSchema: false);
            return _connectionString;
        }
    }

    /// <summary>Applies this database's provider and migration settings to a context builder.</summary>
    public void Configure(DbContextOptionsBuilder builder)
    {
        EnsureDatabaseProvisionedSync(wantsSchema: false);
        _configure(builder);
    }

    public DbContextOptions<ApplicationDbContext> CreateOptions()
    {
        EnsureDatabaseProvisionedSync(wantsSchema: false);
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        _configure(builder);
        return builder.Options;
    }

    public Task<ApplicationDbContext> CreateContextAsync(
        CancellationToken cancellationToken = default
    ) => CreateContextAsync(ensureSchema: true, cancellationToken);

    /// <summary>
    /// Creates a context against this database. When <paramref name="ensureSchema"/> is false the
    /// caller is responsible for creating the schema (for example by running migrations), so the
    /// database is created empty; when true the schema comes from the template (or, if the database
    /// was already provisioned empty, from <c>EnsureCreated</c>).
    /// </summary>
    public async Task<ApplicationDbContext> CreateContextAsync(
        bool ensureSchema,
        CancellationToken cancellationToken = default
    )
    {
        await ProvisionDatabaseAsync(ensureSchema, cancellationToken).ConfigureAwait(false);
        var context = new ApplicationDbContext(CreateOptions());
        if (ensureSchema)
        {
            await EnsureCreatedAsync(context, cancellationToken).ConfigureAwait(false);
        }

        return context;
    }

    public ApplicationDbContext CreateContext() =>
        CreateContextAsync(CancellationToken.None).GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        // Taking the init lock makes a dispose that races a lazy provision wait for the create, so it
        // cannot drop a database that is still being created. The lock itself is deliberately never
        // disposed: a SemaphoreSlim without a wait handle needs no cleanup, and disposing it would
        // race a caller that is still waiting on it. The marker makes later provision attempts skip
        // the create (the container is ephemeral, so a skipped drop is harmless).
        await _initLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _disposed, 1);
            await _dispose(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task ProvisionDatabaseAsync(bool wantsSchema, CancellationToken cancellationToken)
    {
        if (_provisionPostgres is null || Volatile.Read(ref _databaseProvisioned) != 0)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _databaseProvisioned) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            SchemaFromTemplate = await _provisionPostgres(wantsSchema, cancellationToken)
                .ConfigureAwait(false);
            if (SchemaFromTemplate)
            {
                _initialized = true;
            }

            Volatile.Write(ref _databaseProvisioned, 1);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private void EnsureDatabaseProvisionedSync(bool wantsSchema)
    {
        if (
            _provisionPostgres is null
            || Volatile.Read(ref _databaseProvisioned) != 0
            || Volatile.Read(ref _disposed) != 0
        )
        {
            return;
        }

        // Run on the thread pool: callers may be on a synchronization context, and blocking it while
        // the Npgsql continuations need it would deadlock.
        Task.Run(() => ProvisionDatabaseAsync(wantsSchema, CancellationToken.None))
            .GetAwaiter()
            .GetResult();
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

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await context.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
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

    internal static TestDatabase CreatePostgres(PostgresTestServer server)
    {
        string baseConnectionString = server.BaseConnectionString;
        string databaseName = $"tests_{Guid.NewGuid():N}";

        string connectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = databaseName,
        }.ConnectionString;

        async Task<bool> ProvisionPostgres(bool wantsSchema, CancellationToken token)
        {
            await CreateDatabaseWithRetryAsync(
                    server.AdminDataSource,
                    databaseName,
                    wantsSchema ? PostgresTemplateDatabase.Name : null,
                    token
                )
                .ConfigureAwait(false);
            return wantsSchema;
        }

        async Task Dispose(CancellationToken token)
        {
            // Best effort: a failed drop must not fail an otherwise passing test. The container is
            // ephemeral (WithCleanUp(true)), so any leftovers are reclaimed with it.
            try
            {
                await using var adminConnection = await server
                    .AdminDataSource.OpenConnectionAsync(token)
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
            builder => PostgresTemplateDatabase.ConfigureContextOptions(builder, connectionString),
            Dispose,
            ProvisionPostgres
        );
    }

    private static async Task CreateDatabaseWithRetryAsync(
        NpgsqlDataSource adminDataSource,
        string databaseName,
        string? templateDatabaseName,
        CancellationToken cancellationToken
    )
    {
        const int maxAttempts = 3;
        string createSql = templateDatabaseName is null
            ? $"CREATE DATABASE \"{databaseName}\""
            : $"CREATE DATABASE \"{databaseName}\" TEMPLATE \"{templateDatabaseName}\"";
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using var adminConnection = await adminDataSource
                    .OpenConnectionAsync(cancellationToken)
                    .ConfigureAwait(false);
                await using var createDatabase = adminConnection.CreateCommand();
                createDatabase.CommandText = createSql;
                await createDatabase.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateDatabase)
            {
                return;
            }
            catch when (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }
}
