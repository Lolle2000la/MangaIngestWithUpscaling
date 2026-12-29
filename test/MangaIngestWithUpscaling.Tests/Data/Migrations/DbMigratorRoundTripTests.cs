using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Data.LogModel;
using MangaIngestWithUpscaling.Data.Postgres;
using MangaIngestWithUpscaling.Data.Sqlite;
using MangaIngestWithUpscaling.DbMigrator;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MangaIngestWithUpscaling.Tests.Data.Migrations;

/// <summary>
/// End-to-end tests for <see cref="DataMigrator"/>: real SQLite databases and a throwaway
/// PostgreSQL container, exercising both directions, sequence reset and log copying. These require
/// Docker, so they only run in the PostgreSQL pass (TEST_DB_PROVIDER=postgres).
/// </summary>
[Trait("Category", "Integration")]
public class DbMigratorRoundTripTests
{
    private const string SkipReason =
        "Set TEST_DB_PROVIDER=postgres to run the DbMigrator round-trip tests (Docker required).";

    [Fact]
    public async Task Migrate_SqliteToPostgresAndBack_PreservesApplicationDataAndResetsSequences()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase sqliteSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase postgresTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );
        await using TestDatabase sqliteTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );

        int chapterId;
        await using (ApplicationDbContext seed = sqliteSource.CreateContext())
        {
            var library = new Library
            {
                Name = "Round Trip Library",
                NotUpscaledLibraryPath = "/regular",
                UpscaledLibraryPath = "/upscaled",
                IngestPaths =
                {
                    new LibraryIngestPath { Path = "/ingest", SortOrder = 0 },
                },
            };
            var manga = new Manga { PrimaryTitle = "Round Trip Manga", Library = library };
            var chapter = new Chapter
            {
                FileName = "chapter1.cbz",
                RelativePath = "Round Trip Manga/chapter1.cbz",
                Manga = manga,
            };
            seed.AddRange(library, manga, chapter);
            await seed.SaveChangesAsync(ct);

            chapterId = chapter.Id;
            seed.PersistedTasks.Add(
                new PersistedTask
                {
                    Data = new DetectSplitCandidatesTask(chapterId, detectorVersion: 1),
                    Status = PersistedTaskStatus.Pending,
                    Order = 1,
                }
            );
            await seed.SaveChangesAsync(ct);

            // Per-page upscale metadata: a shared model-file lookup, one page pointing at it, and
            // the chapter's backfill sync state. UpscaleModelFiles is an identity table, so this
            // also exercises its sequence reset on the way to PostgreSQL.
            UpscaleModelFile customModelFile = new()
            {
                Id = UpscalerMarkerSchemaLimits.CustomModelIdMinimum,
                FileName = "roundtrip-model.onnx",
                Model = null,
            };
            UpscaleModelFile knownModelFile = new()
            {
                Id = (int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                FileName = UpscaleModelMapping.GetFileName(
                    UpscaleModel.MangaJaNai2x1200pV1Esrgan70k
                )!,
                Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            };
            seed.UpscaleModelFiles.AddRange(customModelFile, knownModelFile);
            await seed.SaveChangesAsync(ct);

            var chapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                EntryName = "volume1/001.jpg",
            };
            seed.ChapterPages.Add(chapterPage);
            await seed.SaveChangesAsync(ct);

            seed.ChapterPageUpscales.Add(
                new ChapterPageUpscale
                {
                    ChapterPageId = chapterPage.Id,
                    Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                    ModelFileId = customModelFile.Id,
                    UpscalerVersion = "9.9.9",
                    // Identity + encoding snapshot: proves the migrator copies the new columns
                    // verbatim, including Avif — whose stored value is 0 and must never be
                    // confused with a NULL "unknown".
                    OutputEntryName = "volume1/001.webp",
                    CompressionFormat = CompressionFormat.Avif,
                    Quality = 90,
                }
            );
            seed.ChapterUpscaleSyncStates.Add(
                new ChapterUpscaleSyncState
                {
                    ChapterId = chapter.Id,
                    Status = ChapterUpscaleSyncStatus.Synced,
                }
            );
            await seed.SaveChangesAsync(ct);
        }

        // SQLite -> PostgreSQL
        await DataMigrator.MigrateAsync(
            new MigratorOptions(
                DatabaseProvider.Sqlite,
                sqliteSource.ConnectionString,
                DatabaseProvider.Postgres,
                postgresTarget.ConnectionString,
                BatchSize: 500,
                Force: false,
                IncludeLogs: false,
                FromLogsConnection: null,
                ToLogsConnection: null
            ),
            _ => { },
            ct
        );

        await using (
            ApplicationDbContext postgres = await postgresTarget.CreateContextAsync(
                ensureSchema: false,
                ct
            )
        )
        {
            Assert.Equal(1, await postgres.Libraries.CountAsync(ct));
            Assert.Equal(1, await postgres.LibraryIngestPaths.CountAsync(ct));
            Assert.Equal(1, await postgres.MangaSeries.CountAsync(ct));
            Assert.Equal(1, await postgres.Chapters.CountAsync(ct));

            PersistedTask task = await postgres.PersistedTasks.SingleAsync(ct);
            var data = Assert.IsType<DetectSplitCandidatesTask>(task.Data);
            Assert.Equal(chapterId, data.ChapterId);

            // The per-page upscale metadata tables were copied too, including both model identity
            // kinds (known shipped row with deterministic enum identity, custom row with reserved id).
            Assert.Equal(2, await postgres.UpscaleModelFiles.CountAsync(ct));
            UpscaleModelFile migratedCustomModel = await postgres
                .UpscaleModelFiles.AsNoTracking()
                .SingleAsync(f => f.FileName == "roundtrip-model.onnx", ct);
            Assert.Equal(UpscalerMarkerSchemaLimits.CustomModelIdMinimum, migratedCustomModel.Id);
            Assert.Null(migratedCustomModel.Model);
            UpscaleModelFile migratedKnownModel = await postgres
                .UpscaleModelFiles.AsNoTracking()
                .SingleAsync(
                    f =>
                        f.FileName
                        == UpscaleModelMapping.GetFileName(
                            UpscaleModel.MangaJaNai2x1200pV1Esrgan70k
                        ),
                    ct
                );
            Assert.Equal((int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, migratedKnownModel.Id);
            Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, migratedKnownModel.Model);
            Assert.Equal(1, await postgres.ChapterPageUpscales.CountAsync(ct));
            Assert.Equal(1, await postgres.ChapterUpscaleSyncStates.CountAsync(ct));

            // The migrated page row carries its identity and encoding snapshot verbatim — the
            // Avif format included, which stores as 0 and must not read back as null.
            ChapterPageUpscale migratedPage = await postgres
                .ChapterPageUpscales.Include(p => p.ChapterPage)
                .Include(p => p.ModelFile)
                .SingleAsync(ct);
            Assert.Equal("volume1/001.jpg", migratedPage.ChapterPage.EntryName);
            Assert.Equal("volume1/001.webp", migratedPage.OutputEntryName);
            Assert.Equal(CompressionFormat.Avif, migratedPage.CompressionFormat);
            Assert.Equal(90, migratedPage.Quality);
            Assert.Equal("roundtrip-model.onnx", migratedPage.ModelFile!.FileName);

            // If sequences were not reset this would collide with the migrated row (Id = 1).
            postgres.Libraries.Add(
                new Library
                {
                    Name = "Added After Migration",
                    NotUpscaledLibraryPath = "/regular2",
                    IngestPaths = { new LibraryIngestPath { Path = "/ingest2" } },
                }
            );
            await postgres.SaveChangesAsync(ct);
            Assert.Equal(2, await postgres.Libraries.CountAsync(ct));

            // UpscaleModelFiles is an identity table as well: a row added after migration must not
            // collide with the migrated one, which proves its sequence was advanced.
            postgres.UpscaleModelFiles.Add(
                new UpscaleModelFile { FileName = "added-after-migration.onnx" }
            );
            await postgres.SaveChangesAsync(ct);
            Assert.Equal(3, await postgres.UpscaleModelFiles.CountAsync(ct));
        }

        // PostgreSQL -> SQLite
        await DataMigrator.MigrateAsync(
            new MigratorOptions(
                DatabaseProvider.Postgres,
                postgresTarget.ConnectionString,
                DatabaseProvider.Sqlite,
                sqliteTarget.ConnectionString,
                BatchSize: 500,
                Force: false,
                IncludeLogs: false,
                FromLogsConnection: null,
                ToLogsConnection: null
            ),
            _ => { },
            ct
        );

        await using ApplicationDbContext roundTripped = await sqliteTarget.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        Assert.Equal(2, await roundTripped.Libraries.CountAsync(ct));
        // The library added after the first leg (to prove the sequence reset) also has an ingest path.
        Assert.Equal(2, await roundTripped.LibraryIngestPaths.CountAsync(ct));
        PersistedTask roundTrippedTask = await roundTripped
            .PersistedTasks.Where(t => t.Id == 1)
            .SingleAsync(ct);
        var roundTrippedData = Assert.IsType<DetectSplitCandidatesTask>(roundTrippedTask.Data);
        Assert.Equal(chapterId, roundTrippedData.ChapterId);

        // The page row survived the return leg with its identity and encoding snapshot intact.
        ChapterPageUpscale roundTrippedPage = await roundTripped
            .ChapterPageUpscales.Include(p => p.ChapterPage)
            .SingleAsync(ct);
        Assert.Equal("volume1/001.jpg", roundTrippedPage.ChapterPage.EntryName);
        Assert.Equal("volume1/001.webp", roundTrippedPage.OutputEntryName);
        Assert.Equal(CompressionFormat.Avif, roundTrippedPage.CompressionFormat);
        Assert.Equal(90, roundTrippedPage.Quality);
        UpscaleModelFile roundTrippedKnown = await roundTripped
            .UpscaleModelFiles.AsNoTracking()
            .SingleAsync(
                f =>
                    f.FileName
                    == UpscaleModelMapping.GetFileName(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k),
                ct
            );
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, roundTrippedKnown.Model);
        UpscaleModelFile roundTrippedCustom = await roundTripped
            .UpscaleModelFiles.AsNoTracking()
            .SingleAsync(f => f.FileName == "roundtrip-model.onnx", ct);
        Assert.Null(roundTrippedCustom.Model);
        Assert.Equal(UpscalerMarkerSchemaLimits.CustomModelIdMinimum, roundTrippedCustom.Id);
    }

    [Fact]
    public async Task Migrate_FromSqliteToPostgres_WarnsAboutUnresolvedTaskPayload_AndStillCopiesRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase sqliteSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase postgresTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );

        int taskId;
        await using (ApplicationDbContext seed = sqliteSource.CreateContext())
        {
            var task = new PersistedTask
            {
                Data = new DetectSplitCandidatesTask(chapterId: 1, detectorVersion: 1),
                Status = PersistedTaskStatus.Pending,
                Order = 1,
            };
            seed.PersistedTasks.Add(task);
            await seed.SaveChangesAsync(ct);
            taskId = task.Id;
        }

        // Replace the payload with an unknown discriminator: it deserializes to a bare BaseTask, as a
        // row left behind by an older version would.
        await using (var connection = new SqliteConnection(sqliteSource.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using SqliteCommand update = connection.CreateCommand();
            update.CommandText =
                "UPDATE \"PersistedTasks\" SET \"Data\" = @payload WHERE \"Id\" = @id";
            update.Parameters.AddWithValue(
                "@payload",
                """{"$type":"RemovedTaskType","RetryFor":0}"""
            );
            update.Parameters.AddWithValue("@id", taskId);
            await update.ExecuteNonQueryAsync(ct);
        }

        List<string> logs = new();
        await DataMigrator.MigrateAsync(
            new MigratorOptions(
                DatabaseProvider.Sqlite,
                sqliteSource.ConnectionString,
                DatabaseProvider.Postgres,
                postgresTarget.ConnectionString,
                BatchSize: 500,
                Force: false,
                IncludeLogs: false,
                FromLogsConnection: null,
                ToLogsConnection: null
            ),
            logs.Add,
            ct
        );

        Assert.Contains(logs, line =>
            line.Contains("Warning", StringComparison.Ordinal)
            && line.Contains($"row {taskId}", StringComparison.Ordinal)
            && line.Contains("$type", StringComparison.Ordinal)
        );

        // The warning must not stop the copy.
        await using ApplicationDbContext target = await postgresTarget.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        PersistedTask copied = await target.PersistedTasks.SingleAsync(ct);
        Assert.Equal(typeof(BaseTask), copied.Data.GetType());
    }

    [Fact]
    public async Task Migrate_FromPostgresToSqlite_CopiesLogs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase postgresSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );
        await using TestDatabase sqliteTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase sqliteLogsTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );

        // Create the application schema so the migrator's table queries work.
        await using (ApplicationDbContext schema = await postgresSource.CreateContextAsync(ct)) { }

        // Seed a log row in the PostgreSQL source.
        await using (var connection = new NpgsqlConnection(postgresSource.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using (NpgsqlCommand create = connection.CreateCommand())
            {
                create.CommandText = PostgresLogging.CreateTableSql;
                await create.ExecuteNonQueryAsync(ct);
            }

            await using NpgsqlCommand insert = connection.CreateCommand();
            insert.CommandText =
                "INSERT INTO \"Logs\" (\"Timestamp\", \"Level\", \"RenderedMessage\", \"Properties\") "
                + "VALUES (now(), 'Information', 'hello from postgres', '{}')";
            await insert.ExecuteNonQueryAsync(ct);
        }

        await DataMigrator.MigrateAsync(
            new MigratorOptions(
                DatabaseProvider.Postgres,
                postgresSource.ConnectionString,
                DatabaseProvider.Sqlite,
                sqliteTarget.ConnectionString,
                BatchSize: 500,
                Force: false,
                IncludeLogs: true,
                FromLogsConnection: null,
                ToLogsConnection: sqliteLogsTarget.ConnectionString
            ),
            _ => { },
            ct
        );

        var optionsBuilder = new DbContextOptionsBuilder<LoggingDbContext>();
        DatabaseSetup.UseDatabaseProvider(
            optionsBuilder,
            DatabaseProvider.Sqlite,
            sqliteLogsTarget.ConnectionString,
            typeof(SqliteMigrationsAssemblyMarker).Assembly.FullName!
        );
        await using var logContext = new LoggingDbContext(optionsBuilder.Options);
        Log log = await logContext.LogEntries.SingleAsync(ct);
        Assert.Equal("hello from postgres", log.RenderedMessage);
    }

    [Fact]
    public async Task Migrate_FromSqliteToPostgres_CopiesLogs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase sqliteSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase sqliteLogsSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase postgresTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );

        // Create the application schema so the migrator's table queries work.
        await using (ApplicationDbContext schema = sqliteSource.CreateContext()) { }

        // Seed a log row in the separate SQLite logs database.
        await using (var connection = new SqliteConnection(sqliteLogsSource.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using (SqliteCommand create = connection.CreateCommand())
            {
                create.CommandText = SqliteLogsDdl;
                await create.ExecuteNonQueryAsync(ct);
            }

            await using SqliteCommand insert = connection.CreateCommand();
            insert.CommandText =
                "INSERT INTO \"Logs\" (\"Timestamp\", \"Level\", \"RenderedMessage\", \"Properties\") "
                + "VALUES (datetime('now'), 'Warning', 'hello from sqlite', '{}')";
            await insert.ExecuteNonQueryAsync(ct);
        }

        await DataMigrator.MigrateAsync(
            new MigratorOptions(
                DatabaseProvider.Sqlite,
                sqliteSource.ConnectionString,
                DatabaseProvider.Postgres,
                postgresTarget.ConnectionString,
                BatchSize: 500,
                Force: false,
                IncludeLogs: true,
                FromLogsConnection: sqliteLogsSource.ConnectionString,
                ToLogsConnection: null
            ),
            _ => { },
            ct
        );

        var optionsBuilder = new DbContextOptionsBuilder<LoggingDbContext>();
        DatabaseSetup.UseDatabaseProvider(
            optionsBuilder,
            DatabaseProvider.Postgres,
            postgresTarget.ConnectionString,
            typeof(PostgresMigrationsAssemblyMarker).Assembly.FullName!
        );
        await using var logContext = new LoggingDbContext(optionsBuilder.Options);
        Log log = await logContext.LogEntries.SingleAsync(ct);
        Assert.Equal("hello from sqlite", log.RenderedMessage);
    }

    [Fact]
    public async Task Migrate_FromSqliteToPostgres_CopiedLogsDoNotBlockNewLogWrites()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase sqliteSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase sqliteLogsSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase postgresTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );

        await using (ApplicationDbContext schema = sqliteSource.CreateContext()) { }
        await SeedSqliteLogAsync(sqliteLogsSource.ConnectionString, "hello from sqlite", ct);

        await DataMigrator.MigrateAsync(
            new MigratorOptions(
                DatabaseProvider.Sqlite,
                sqliteSource.ConnectionString,
                DatabaseProvider.Postgres,
                postgresTarget.ConnectionString,
                BatchSize: 500,
                Force: false,
                IncludeLogs: true,
                FromLogsConnection: sqliteLogsSource.ConnectionString,
                ToLogsConnection: null
            ),
            _ => { },
            ct
        );

        await using LoggingDbContext logContext = CreateLoggingContext(
            DatabaseProvider.Postgres,
            postgresTarget.ConnectionString
        );
        Log copied = await logContext.LogEntries.AsNoTracking().SingleAsync(ct);
        Assert.Equal("hello from sqlite", copied.RenderedMessage);

        // Regression guard: the application writes logs through a sink that omits "Id". If the
        // identity sequence is not advanced past the copied id, this insert collides and throws.
        logContext.LogEntries.Add(
            new Log
            {
                Timestamp = DateTime.UtcNow,
                Level = "Information",
                RenderedMessage = "written after migration",
                Properties = "{}",
            }
        );
        await logContext.SaveChangesAsync(ct);

        Assert.Equal(2, await logContext.LogEntries.AsNoTracking().CountAsync(ct));
    }

    [Fact]
    public async Task Migrate_FromSqliteToPostgres_WithForce_ClearsExistingLogs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase sqliteSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase sqliteLogsSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase postgresTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );

        await using (ApplicationDbContext schema = sqliteSource.CreateContext()) { }
        await SeedSqliteLogAsync(sqliteLogsSource.ConnectionString, "hello from sqlite", ct);
        await SeedPostgresLogAsync(postgresTarget.ConnectionString, "stale target log", ct);

        await DataMigrator.MigrateAsync(
            new MigratorOptions(
                DatabaseProvider.Sqlite,
                sqliteSource.ConnectionString,
                DatabaseProvider.Postgres,
                postgresTarget.ConnectionString,
                BatchSize: 500,
                Force: true,
                IncludeLogs: true,
                FromLogsConnection: sqliteLogsSource.ConnectionString,
                ToLogsConnection: null
            ),
            _ => { },
            ct
        );

        await using LoggingDbContext logContext = CreateLoggingContext(
            DatabaseProvider.Postgres,
            postgresTarget.ConnectionString
        );
        Log single = await logContext.LogEntries.AsNoTracking().SingleAsync(ct);
        Assert.Equal("hello from sqlite", single.RenderedMessage);
    }

    [Fact]
    public async Task Migrate_FromSqliteToPostgres_WithoutForce_RefusesANonEmptyLogTable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase sqliteSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase sqliteLogsSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase postgresTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );

        // Seed an application row so this test proves the logs refusal happens before the copy.
        await using (ApplicationDbContext seed = sqliteSource.CreateContext())
        {
            seed.Libraries.Add(
                new Library { Name = "Should Not Be Copied", NotUpscaledLibraryPath = "/regular" }
            );
            await seed.SaveChangesAsync(ct);
        }

        await SeedSqliteLogAsync(sqliteLogsSource.ConnectionString, "hello from sqlite", ct);
        await SeedPostgresLogAsync(postgresTarget.ConnectionString, "stale target log", ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DataMigrator.MigrateAsync(
                new MigratorOptions(
                    DatabaseProvider.Sqlite,
                    sqliteSource.ConnectionString,
                    DatabaseProvider.Postgres,
                    postgresTarget.ConnectionString,
                    BatchSize: 500,
                    Force: false,
                    IncludeLogs: true,
                    FromLogsConnection: sqliteLogsSource.ConnectionString,
                    ToLogsConnection: null
                ),
                _ => { },
                ct
            )
        );

        // The refusal must be non-destructive: the stale row is still the only row there.
        await using LoggingDbContext logContext = CreateLoggingContext(
            DatabaseProvider.Postgres,
            postgresTarget.ConnectionString
        );
        Log single = await logContext.LogEntries.AsNoTracking().SingleAsync(ct);
        Assert.Equal("stale target log", single.RenderedMessage);

        // The logs guard runs before the application tables are copied, so the target app tables
        // are still empty even though the source had a row.
        await using ApplicationDbContext appContext = await postgresTarget.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        Assert.Equal(0, await appContext.Libraries.CountAsync(ct));
    }

    [Fact]
    public async Task Migrate_FromPostgresToSqlite_SkipsLogsWhenSourceLogsTableMissing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase postgresSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );
        await using TestDatabase sqliteTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase sqliteLogsTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );

        // EnsureCreated builds the application schema; Logs is not part of it, so this source
        // genuinely has no Logs relation for EF to query.
        await using (ApplicationDbContext seed = await postgresSource.CreateContextAsync(ct))
        {
            seed.Libraries.Add(
                new Library { Name = "No Logs Source", NotUpscaledLibraryPath = "/regular" }
            );
            await seed.SaveChangesAsync(ct);
        }

        await DataMigrator.MigrateAsync(
            new MigratorOptions(
                DatabaseProvider.Postgres,
                postgresSource.ConnectionString,
                DatabaseProvider.Sqlite,
                sqliteTarget.ConnectionString,
                BatchSize: 500,
                Force: false,
                IncludeLogs: true,
                FromLogsConnection: null,
                ToLogsConnection: sqliteLogsTarget.ConnectionString
            ),
            _ => { },
            ct
        );

        await using ApplicationDbContext target = await sqliteTarget.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        Assert.Equal(1, await target.Libraries.CountAsync(ct));

        // The missing source table must be skipped, not created on the target.
        await using var logsConnection = new SqliteConnection(sqliteLogsTarget.ConnectionString);
        await logsConnection.OpenAsync(ct);
        await using SqliteCommand check = logsConnection.CreateCommand();
        check.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Logs';";
        Assert.Equal(0L, (long)(await check.ExecuteScalarAsync(ct))!);
    }

    /// <summary>
    /// The application-table clear and copy share one target transaction: cancelling the copy after
    /// <c>--force</c> cleared the target must roll that clear back rather than leave the target
    /// empty or partially populated.
    /// </summary>
    [Fact]
    public async Task Migrate_CancelledAfterForceClear_RollsBackTheTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase sqliteSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase postgresTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );

        await using (ApplicationDbContext seed = sqliteSource.CreateContext())
        {
            seed.Libraries.Add(
                new Library
                {
                    Name = "Rollback Library",
                    NotUpscaledLibraryPath = "/regular",
                    IngestPaths = { new LibraryIngestPath { Path = "/ingest" } },
                }
            );
            await seed.SaveChangesAsync(ct);
        }

        // Migrate once so the target holds a committed row that --force would otherwise remove.
        await DataMigrator.MigrateAsync(
            SqliteToPostgres(sqliteSource, postgresTarget, force: false),
            _ => { },
            ct
        );
        await AssertTargetLibraryCountAsync(postgresTarget, expected: 1, ct);

        // Re-run with --force, cancelling as soon as the first copy begins. The clear must roll back.
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DataMigrator.MigrateAsync(
                SqliteToPostgres(sqliteSource, postgresTarget, force: true),
                message =>
                {
                    if (message.Contains(": migrating", StringComparison.Ordinal))
                    {
                        cts.Cancel();
                    }
                },
                cts.Token
            )
        );

        await AssertTargetLibraryCountAsync(postgresTarget, expected: 1, ct);
    }

    [Fact]
    public async Task Migrate_UpscaleModelFilesLookupTable_SequenceFloorKeepsGeneratedIdsAboveCustomMinimum()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        int knownId = (int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k;
        int customMinimum = UpscalerMarkerSchemaLimits.CustomModelIdMinimum;
        int customMaximum = customMinimum;
        Assert.True(knownId < customMinimum);

        var cases = new (
            string Name,
            TestDatabaseBackend Source,
            TestDatabaseBackend Target,
            string Seed,
            int ExpectedId
        )[]
        {
            (
                "sqlite-empty-to-postgres",
                TestDatabaseBackend.Sqlite,
                TestDatabaseBackend.Postgres,
                "empty",
                customMinimum
            ),
            (
                "sqlite-known-only-to-postgres",
                TestDatabaseBackend.Sqlite,
                TestDatabaseBackend.Postgres,
                "known",
                customMinimum
            ),
            (
                "sqlite-custom-max-to-postgres",
                TestDatabaseBackend.Sqlite,
                TestDatabaseBackend.Postgres,
                "custom",
                customMaximum + 1
            ),
            (
                "postgres-empty-to-sqlite",
                TestDatabaseBackend.Postgres,
                TestDatabaseBackend.Sqlite,
                "empty",
                customMinimum
            ),
            (
                "postgres-known-only-to-sqlite",
                TestDatabaseBackend.Postgres,
                TestDatabaseBackend.Sqlite,
                "known",
                customMinimum
            ),
            (
                "postgres-custom-max-to-sqlite",
                TestDatabaseBackend.Postgres,
                TestDatabaseBackend.Sqlite,
                "custom",
                customMaximum + 1
            ),
        };

        foreach (var testCase in cases)
        {
            await using TestDatabase source = TestDatabaseFactory.Create(testCase.Source);
            await using TestDatabase target = TestDatabaseFactory.Create(testCase.Target);
            await using (ApplicationDbContext seed = await source.CreateContextAsync(ct))
            {
                if (testCase.Seed == "known")
                {
                    seed.UpscaleModelFiles.Add(
                        new UpscaleModelFile
                        {
                            Id = knownId,
                            FileName = UpscaleModelMapping.GetFileName(
                                UpscaleModel.MangaJaNai2x1200pV1Esrgan70k
                            )!,
                            Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                        }
                    );
                    await seed.SaveChangesAsync(ct);
                }
                else if (testCase.Seed == "custom")
                {
                    seed.UpscaleModelFiles.Add(
                        new UpscaleModelFile
                        {
                            Id = customMaximum,
                            FileName = "custom-max.onnx",
                            Model = null,
                        }
                    );
                    await seed.SaveChangesAsync(ct);
                }
            }

            await DataMigrator.MigrateAsync(
                new MigratorOptions(
                    ToDatabaseProvider(testCase.Source),
                    source.ConnectionString,
                    ToDatabaseProvider(testCase.Target),
                    target.ConnectionString,
                    BatchSize: 500,
                    Force: false,
                    IncludeLogs: false,
                    FromLogsConnection: null,
                    ToLogsConnection: null
                ),
                _ => { },
                ct
            );

            await using ApplicationDbContext verify = await target.CreateContextAsync(
                ensureSchema: false,
                ct
            );
            var generated = new UpscaleModelFile { FileName = "generated-after-migration.onnx" };
            verify.UpscaleModelFiles.Add(generated);
            await verify.SaveChangesAsync(ct);

            Assert.True(
                generated.Id == testCase.ExpectedId,
                $"{testCase.Name}: expected the next generated UpscaleModelFiles id to be {testCase.ExpectedId}, got {generated.Id}."
            );
        }
    }

    private static DatabaseProvider ToDatabaseProvider(TestDatabaseBackend backend) =>
        backend == TestDatabaseBackend.Sqlite ? DatabaseProvider.Sqlite : DatabaseProvider.Postgres;

    private static MigratorOptions SqliteToPostgres(
        TestDatabase source,
        TestDatabase target,
        bool force
    ) =>
        new(
            DatabaseProvider.Sqlite,
            source.ConnectionString,
            DatabaseProvider.Postgres,
            target.ConnectionString,
            BatchSize: 500,
            Force: force,
            IncludeLogs: false,
            FromLogsConnection: null,
            ToLogsConnection: null
        );

    private static async Task AssertTargetLibraryCountAsync(
        TestDatabase target,
        int expected,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext context = await target.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        Assert.Equal(expected, await context.Libraries.CountAsync(ct));
    }

    private static LoggingDbContext CreateLoggingContext(
        DatabaseProvider provider,
        string connectionString
    )
    {
        var optionsBuilder = new DbContextOptionsBuilder<LoggingDbContext>();
        DatabaseSetup.UseDatabaseProvider(
            optionsBuilder,
            provider,
            connectionString,
            provider == DatabaseProvider.Sqlite
                ? typeof(SqliteMigrationsAssemblyMarker).Assembly.FullName!
                : typeof(PostgresMigrationsAssemblyMarker).Assembly.FullName!
        );
        return new LoggingDbContext(optionsBuilder.Options);
    }

    private static async Task SeedSqliteLogAsync(
        string connectionString,
        string message,
        CancellationToken ct
    )
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using (SqliteCommand create = connection.CreateCommand())
        {
            create.CommandText = SqliteLogsDdl;
            await create.ExecuteNonQueryAsync(ct);
        }

        await using SqliteCommand insert = connection.CreateCommand();
        insert.CommandText =
            "INSERT INTO \"Logs\" (\"Timestamp\", \"Level\", \"RenderedMessage\", \"Properties\") "
            + "VALUES (datetime('now'), 'Warning', @message, '{}')";
        insert.Parameters.AddWithValue("@message", message);
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static async Task SeedPostgresLogAsync(
        string connectionString,
        string message,
        CancellationToken ct
    )
    {
        await using LoggingDbContext logContext = CreateLoggingContext(
            DatabaseProvider.Postgres,
            connectionString
        );
        await logContext.Database.ExecuteSqlRawAsync(PostgresLogging.CreateTableSql, ct);
        logContext.LogEntries.Add(
            new Log
            {
                Timestamp = DateTime.UtcNow,
                Level = "Information",
                RenderedMessage = message,
                Properties = "{}",
            }
        );
        await logContext.SaveChangesAsync(ct);
    }

    private const string SqliteLogsDdl = """
        CREATE TABLE IF NOT EXISTS "Logs" (
            "Id" INTEGER PRIMARY KEY AUTOINCREMENT,
            "Timestamp" TEXT NOT NULL,
            "Level" TEXT,
            "Exception" TEXT,
            "RenderedMessage" TEXT,
            "Properties" TEXT
        );
        """;
}
