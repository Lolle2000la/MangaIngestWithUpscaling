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
/// Schema-backed databases are cloned from a template built once per process instead of running
/// <c>EnsureCreated</c> for every test: PostgreSQL via <c>CREATE DATABASE ... TEMPLATE</c> and SQLite
/// via <c>SqliteConnection.BackupDatabase</c> from an in-memory template. Databases whose first use
/// is a non-schema path (migrations, application startup) keep a blank database so the migration
/// path still sees an empty schema.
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
            // The throwaway cluster's initdb fsync pass dominates container startup (~5 s of the
            // ~6 s); the server itself already runs with fsync off, so skipping the pass is safe
            // and brings startup to roughly 1 s.
            .WithEnvironment("POSTGRES_INITDB_ARGS", "--no-sync")
            .Build();

        await container.StartAsync().ConfigureAwait(false);
        try
        {
            string baseConnectionString = container.GetConnectionString();
            await PostgresTemplateDatabase
                .EnsureCreatedAsync(baseConnectionString)
                .ConfigureAwait(false);
            // Created after the template build, whose ClearAllPools would otherwise drop this
            // pool. Reusing one pooled data source for the admin database avoids opening a fresh
            // physical connection for every test database create and drop.
            NpgsqlDataSource adminDataSource = NpgsqlDataSource.Create(baseConnectionString);
            return new PostgresTestServer(container, baseConnectionString, adminDataSource);
        }
        catch
        {
            // Never leak a container whose template could not be built; the retry starts a fresh
            // one.
            await container.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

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

    internal static async Task EnsureCreatedAsync(string baseConnectionString)
    {
        await CreateTemplateDatabaseAsync(baseConnectionString).ConfigureAwait(false);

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

        await using var adminDataSource = NpgsqlDataSource.Create(baseConnectionString);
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

    private static async Task CreateTemplateDatabaseAsync(string baseConnectionString)
    {
        await using var adminDataSource = NpgsqlDataSource.Create(baseConnectionString);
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
/// Builds the per-process schema template that schema-backed SQLite test databases are cloned from.
/// Creating the schema once here instead of once per test removes the ~15–24 ms <c>EnsureCreated</c>
/// cost from every SQLite test; a clone via <see cref="SqliteConnection.BackupDatabase"/> takes
/// ~0.16 ms and is fully isolated from the template and from other clones. Databases touched before
/// schema creation (migrations, startup tests) are not cloned over and fall back to
/// <c>EnsureCreated</c>.
/// </summary>
internal static class SqliteTemplateDatabase
{
    private static readonly object Sync = new();
    private static SqliteConnection? _keeper;

    internal static void ConfigureSqliteContext(
        DbContextOptionsBuilder builder,
        string connectionString
    ) => builder.UseSqlite(connectionString, sqlite =>
        {
            sqlite.MigrationsAssembly(typeof(SqliteMigrationsAssemblyMarker).Assembly.FullName);
            sqlite.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
        });

    internal static string CreateConnectionString(string name) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = $"file:{name}-{Guid.NewGuid():N}?mode=memory&cache=shared",
        }.ToString();

    /// <summary>
    /// Copies the shared in-memory template schema into <paramref name="destination"/>. The lock
    /// serialises the shared source connection, which parallel tests would otherwise read
    /// concurrently.
    /// </summary>
    internal static void CopyTo(SqliteConnection destination)
    {
        lock (Sync)
        {
            SqliteConnection template = EnsureTemplate();
            template.BackupDatabase(destination);
        }
    }

    private static SqliteConnection EnsureTemplate()
    {
        if (_keeper is not null)
        {
            return _keeper;
        }

        string connectionString = CreateConnectionString("tests_template");
        var keeper = new SqliteConnection(connectionString);
        try
        {
            keeper.Open();

            var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
            ConfigureSqliteContext(builder, connectionString);
            using (var context = new ApplicationDbContext(builder.Options))
            {
                context.Database.EnsureCreated();
            }

            // Only cache the connection once the template built successfully.
            _keeper = keeper;
            return keeper;
        }
        catch
        {
            keeper.Dispose();
            throw;
        }
    }
}

/// <summary>
/// A single isolated test database. Multiple contexts can be created against it. On PostgreSQL the
/// database is created lazily: schema-backed contexts clone the template database, while paths that
/// only read the connection string or build options get an empty database. SQLite creates its
/// in-memory database eagerly and clones its schema from the shared template on the first
/// schema-backed context, unless the database was already accessed another way. <see cref="Configure"/>
/// lets a test register the same context with a DI container.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly Action<DbContextOptionsBuilder> _configure;
    private readonly Func<CancellationToken, Task> _dispose;
    private readonly Func<bool, CancellationToken, Task<bool>>? _provisionPostgres;
    private readonly Action? _provisionSqliteTemplate;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly string _connectionString;
    private bool _initialized;
    private int _databaseProvisioned;
    private int _externallyAccessed;
    private int _disposed;

    private TestDatabase(
        TestDatabaseBackend backend,
        string connectionString,
        Action<DbContextOptionsBuilder> configure,
        Func<CancellationToken, Task> dispose,
        Func<bool, CancellationToken, Task<bool>>? provisionPostgres = null,
        Action? provisionSqliteTemplate = null
    )
    {
        Backend = backend;
        _connectionString = connectionString;
        _configure = configure;
        _dispose = dispose;
        _provisionPostgres = provisionPostgres;
        _provisionSqliteTemplate = provisionSqliteTemplate;
    }

    public TestDatabaseBackend Backend { get; }

    /// <summary>
    /// True when this database's schema was cloned from the shared template database (PostgreSQL or
    /// SQLite). Stays false for empty provisioning and when the schema came from the
    /// <c>EnsureCreated</c> fallback.
    /// </summary>
    internal bool SchemaFromTemplate { get; private set; }

    internal bool IsProvisioned => Volatile.Read(ref _databaseProvisioned) != 0;

    public string ConnectionString
    {
        get
        {
            MarkExternallyAccessed();
            EnsureDatabaseProvisionedSync(wantsSchema: false);
            return _connectionString;
        }
    }

    /// <summary>Applies this database's provider and migration settings to a context builder.</summary>
    public void Configure(DbContextOptionsBuilder builder)
    {
        MarkExternallyAccessed();
        EnsureDatabaseProvisionedSync(wantsSchema: false);
        _configure(builder);
    }

    public DbContextOptions<ApplicationDbContext> CreateOptions()
    {
        MarkExternallyAccessed();
        EnsureDatabaseProvisionedSync(wantsSchema: false);
        return BuildOptions();
    }

    private DbContextOptions<ApplicationDbContext> BuildOptions()
    {
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        _configure(builder);
        return builder.Options;
    }

    private void MarkExternallyAccessed() => Interlocked.Exchange(ref _externallyAccessed, 1);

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
        if (!ensureSchema)
        {
            MarkExternallyAccessed();
        }

        var context = new ApplicationDbContext(BuildOptions());
        if (ensureSchema)
        {
            await EnsureCreatedAsync(context, cancellationToken).ConfigureAwait(false);
        }

        return context;
    }

    public ApplicationDbContext CreateContext() =>
        CreateContextAsync(CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// Creates a context with the shared template schema and applies
    /// <paramref name="configureExtras" /> (for example interceptors) to the options builder.
    /// Unlike <see cref="Configure" /> this does not mark the database as externally accessed, so a
    /// schema-backed context still clones the template schema instead of falling back to
    /// <c>EnsureCreated</c>. A database that was already provisioned empty or accessed directly
    /// still falls back to <c>EnsureCreated</c>.
    /// </summary>
    public ApplicationDbContext CreateContext(Action<DbContextOptionsBuilder> configureExtras)
    {
        ArgumentNullException.ThrowIfNull(configureExtras);

        // Run on the thread pool for the same reason as EnsureDatabaseProvisionedSync: callers may
        // be on a synchronization context, and blocking it while the Npgsql continuations need it
        // would deadlock.
        return Task.Run(() => CreateContextWithExtrasAsync(configureExtras, CancellationToken.None))
            .GetAwaiter()
            .GetResult();
    }

    private async Task<ApplicationDbContext> CreateContextWithExtrasAsync(
        Action<DbContextOptionsBuilder> configureExtras,
        CancellationToken cancellationToken
    )
    {
        await ProvisionDatabaseAsync(wantsSchema: true, cancellationToken).ConfigureAwait(false);

        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        _configure(builder);
        configureExtras(builder);
        var context = new ApplicationDbContext(builder.Options);
        await EnsureCreatedAsync(context, cancellationToken).ConfigureAwait(false);
        return context;
    }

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

            if (_provisionSqliteTemplate is not null && Volatile.Read(ref _externallyAccessed) == 0)
            {
                // The database has no schema yet and nothing has touched it directly, so clone the
                // shared in-memory template instead of paying for EnsureCreated again.
                _provisionSqliteTemplate();
                SchemaFromTemplate = true;
                _initialized = true;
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
        string connectionString = SqliteTemplateDatabase.CreateConnectionString("test");

        var keeper = new SqliteConnection(connectionString);
        keeper.Open();

        async Task Dispose(CancellationToken token)
        {
            await keeper.DisposeAsync();
        }

        void ProvisionTemplate() => SqliteTemplateDatabase.CopyTo(keeper);

        return new TestDatabase(
            TestDatabaseBackend.Sqlite,
            connectionString,
            builder => SqliteTemplateDatabase.ConfigureSqliteContext(builder, connectionString),
            Dispose,
            provisionSqliteTemplate: ProvisionTemplate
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

        TestDatabase? database = null;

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
            // A database that was never provisioned has nothing to drop: skip the pool clear and
            // the admin checkout/round-trip entirely. DisposeAsync holds the init lock, so a
            // provision cannot race this read.
            if (database is { IsProvisioned: false })
            {
                return;
            }

            // Best effort: a failed drop must not fail an otherwise passing test. The container is
            // ephemeral (WithCleanUp(true)), so any leftovers are reclaimed with it.
            try
            {
                // WITH (FORCE) has to terminate idle backends itself when the Npgsql pool for this
                // database still holds one, which was measured at ~100 ms per drop versus ~10 ms
                // with the pool cleared first. Active connections (e.g. contexts disposed after the
                // database) are still handled by WITH (FORCE).
                using (var poolKey = new NpgsqlConnection(connectionString))
                {
                    NpgsqlConnection.ClearPool(poolKey);
                }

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

        database = new TestDatabase(
            TestDatabaseBackend.Postgres,
            connectionString,
            builder => PostgresTemplateDatabase.ConfigureContextOptions(builder, connectionString),
            Dispose,
            ProvisionPostgres
        );
        return database;
    }

    private static async Task CreateDatabaseWithRetryAsync(
        NpgsqlDataSource adminDataSource,
        string databaseName,
        string? templateDatabaseName,
        CancellationToken cancellationToken
    )
    {
        const int maxAttempts = 3;
        // FILE_COPY copies the template's files at the filesystem level instead of streaming the
        // template through the WAL as WAL_LOG does (the PostgreSQL 15+ default), which is a large
        // part of the clone cost for a schema template.
        string createSql = templateDatabaseName is null
            ? $"CREATE DATABASE \"{databaseName}\""
            : $"CREATE DATABASE \"{databaseName}\" TEMPLATE \"{templateDatabaseName}\" STRATEGY = FILE_COPY";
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
