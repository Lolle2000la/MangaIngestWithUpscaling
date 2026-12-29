using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.DbMigrator;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Tests.Data.Migrations;

/// <summary>
/// Verifies the migrator preserves the value-converted columns that are easiest to corrupt:
/// a <c>ulong</c> perceptual hash (SQLite INTEGER ⇄ PostgreSQL numeric(20,0)), the merged-chapter
/// JSON payload, soft-deleted profiles (the migrator must bypass the global query filter) and
/// Unicode/null values.
/// </summary>
[Trait("Category", "Integration")]
public class DbMigratorDataFidelityTests
{
    private const string SkipReason =
        "Set TEST_DB_PROVIDER=postgres to run the DbMigrator fidelity tests (Docker required).";

    private const string UnicodeTitle = "漫画 Ünïcode ①";

    [Fact]
    public async Task Migrate_PreservesTrickyColumnTypesAndSoftDeletedRows()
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

        await SeedAsync(sqliteSource, ct);

        await MigrateAsync(
            DatabaseProvider.Sqlite,
            sqliteSource,
            DatabaseProvider.Postgres,
            postgresTarget,
            force: false,
            ct
        );
        await AssertFidelityAsync(postgresTarget, ct);

        await MigrateAsync(
            DatabaseProvider.Postgres,
            postgresTarget,
            DatabaseProvider.Sqlite,
            sqliteTarget,
            force: false,
            ct
        );
        await AssertFidelityAsync(sqliteTarget, ct);
    }

    [Fact]
    public async Task Migrate_RefusesNonEmptyTargetUnlessForced()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        await using TestDatabase sqliteSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase postgresTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );

        await SeedAsync(sqliteSource, ct);
        await MigrateAsync(
            DatabaseProvider.Sqlite,
            sqliteSource,
            DatabaseProvider.Postgres,
            postgresTarget,
            force: false,
            ct
        );

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                MigrateAsync(
                    DatabaseProvider.Sqlite,
                    sqliteSource,
                    DatabaseProvider.Postgres,
                    postgresTarget,
                    force: false,
                    ct
                )
        );
        Assert.Contains("not empty", exception.Message);

        // --force clears the target and re-copies without duplicating.
        await MigrateAsync(
            DatabaseProvider.Sqlite,
            sqliteSource,
            DatabaseProvider.Postgres,
            postgresTarget,
            force: true,
            ct
        );

        await using ApplicationDbContext target = await postgresTarget.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        Assert.Equal(1, await target.Libraries.CountAsync(ct));
        Assert.Equal(1, await target.FilteredImages.CountAsync(ct));
        Assert.Equal(2, await target.UpscalerProfiles.IgnoreQueryFilters().CountAsync(ct));
    }

    [Fact]
    public async Task Migrate_MultiBatch_CopiesEveryRowExactlyOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(TestDatabaseFactory.Backend != TestDatabaseBackend.Postgres, SkipReason);

        const int rowCount = 250;
        const int batchSize = 50;

        await using TestDatabase sqliteSource = TestDatabaseFactory.Create(
            TestDatabaseBackend.Sqlite
        );
        await using TestDatabase postgresTarget = TestDatabaseFactory.Create(
            TestDatabaseBackend.Postgres
        );

        await using (ApplicationDbContext seed = sqliteSource.CreateContext())
        {
            for (int i = 1; i <= rowCount; i++)
            {
                seed.PersistedTasks.Add(
                    new PersistedTask
                    {
                        Data = new DetectSplitCandidatesTask(chapterId: 1, detectorVersion: 1),
                        Status = PersistedTaskStatus.Pending,
                        Order = i,
                    }
                );
            }

            await seed.SaveChangesAsync(ct);
        }

        await DataMigrator.MigrateAsync(
            new MigratorOptions(
                DatabaseProvider.Sqlite,
                sqliteSource.ConnectionString,
                DatabaseProvider.Postgres,
                postgresTarget.ConnectionString,
                BatchSize: batchSize,
                Force: false,
                IncludeLogs: false,
                FromLogsConnection: null,
                ToLogsConnection: null
            ),
            _ => { },
            ct
        );

        await using ApplicationDbContext target = await postgresTarget.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        Assert.Equal(rowCount, await target.PersistedTasks.CountAsync(ct));
        Assert.Equal(
            rowCount,
            await target.PersistedTasks.Select(t => t.Id).Distinct().CountAsync(ct)
        );
    }

    [Fact]
    public async Task Migrate_PreservesExplicitCreatedAtAndModifiedAt()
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

        var createdAt = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var modifiedAt = new DateTime(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc);

        await using (ApplicationDbContext seed = sqliteSource.CreateContext())
        {
            // The application normally overwrites timestamps on save; seed the historical values so
            // the migrator's SkipTimestampUpdates behavior can be asserted.
            seed.SkipTimestampUpdates = true;
            seed.Libraries.Add(
                new Library
                {
                    Name = "Timestamp Library",
                    NotUpscaledLibraryPath = "/regular",
                    CreatedAt = createdAt,
                    ModifiedAt = modifiedAt,
                }
            );
            await seed.SaveChangesAsync(ct);
        }

        await MigrateAsync(
            DatabaseProvider.Sqlite,
            sqliteSource,
            DatabaseProvider.Postgres,
            postgresTarget,
            force: false,
            ct
        );
        await AssertTimestampsAsync(postgresTarget, createdAt, modifiedAt, ct);

        await MigrateAsync(
            DatabaseProvider.Postgres,
            postgresTarget,
            DatabaseProvider.Sqlite,
            sqliteTarget,
            force: false,
            ct
        );
        await AssertTimestampsAsync(sqliteTarget, createdAt, modifiedAt, ct);
    }

    private static async Task AssertTimestampsAsync(
        TestDatabase database,
        DateTime createdAt,
        DateTime modifiedAt,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext context = await database.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        Library library = await context.Libraries.SingleAsync(ct);
        Assert.Equal(createdAt, library.CreatedAt);
        Assert.Equal(modifiedAt, library.ModifiedAt);
    }

    private static async Task SeedAsync(TestDatabase database, CancellationToken ct)
    {
        await using ApplicationDbContext context = database.CreateContext();

        var library = new Library
        {
            Name = "Fidelity Library",
            NotUpscaledLibraryPath = "/regular",
            UpscaledLibraryPath = "/upscaled",
            IngestPaths =
            {
                new LibraryIngestPath { Path = "/ingest", SortOrder = 0 },
            },
        };
        var manga = new Manga
        {
            PrimaryTitle = UnicodeTitle,
            Author = null,
            Library = library,
        };
        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = $"{UnicodeTitle}/chapter1.cbz",
            Manga = manga,
        };

        context.AddRange(library, manga, chapter);
        context.UpscalerProfiles.AddRange(
            new UpscalerProfile
            {
                Name = "Active profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            },
            new UpscalerProfile
            {
                Name = "Deleted profile",
                ScalingFactor = ScaleFactor.OneX,
                CompressionFormat = CompressionFormat.Avif,
                Quality = 80,
                Deleted = true,
            }
        );
        await context.SaveChangesAsync(ct);

        context.FilteredImages.Add(
            new FilteredImage
            {
                Library = library,
                OriginalFileName = "page 😀.png",
                MimeType = "image/png",
                ContentHash = "abc123",
                ThumbnailBase64 = null,
                FileSizeBytes = 1234567890123,
                PerceptualHash = ulong.MaxValue,
            }
        );

        context.MergedChapterInfos.Add(
            new MergedChapterInfo
            {
                Chapter = chapter,
                MergedChapterNumber = "1",
                OriginalParts = new List<OriginalChapterPart>
                {
                    new()
                    {
                        FileName = "part1.cbz",
                        ChapterNumber = "1.1",
                        Metadata = new ExtractedMetadata(UnicodeTitle, "第１話", "1.1"),
                        OriginalComicInfoXml = "<ComicInfo><Series>漫画</Series></ComicInfo>",
                        PageNames = { "001.png", "002.png" },
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                    },
                    new()
                    {
                        FileName = "part2.cbz",
                        ChapterNumber = "1.2",
                        Metadata = new ExtractedMetadata(UnicodeTitle, null, "1.2"),
                        PageNames = { "003.png" },
                        StartPageIndex = 2,
                        EndPageIndex = 2,
                    },
                },
            }
        );

        // Per-page upscale metadata: a shared model-file lookup, a page row exercising every
        // value-converted / nullable column, and the chapter's backfill sync state.
        UpscaleModelFile customModelFile = new()
        {
            Id = UpscalerMarkerSchemaLimits.CustomModelIdMinimum,
            FileName = "4x_漫画_Ünïcode.onnx",
            Model = null,
        };
        UpscaleModelFile knownModelFile = new()
        {
            Id = (int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            FileName = UpscaleModelMapping.GetFileName(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k)!,
            Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
        };
        context.UpscaleModelFiles.AddRange(customModelFile, knownModelFile);
        await context.SaveChangesAsync(ct);

        var chapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
        {
            ChapterId = chapter.Id,
            PageIndex = 0,
            EntryName = "第１話/001.jpg",
            Width = 1000,
            Height = 1500,
            IsGrayscale = false,
        };
        context.ChapterPages.Add(chapterPage);
        await context.SaveChangesAsync(ct);

        context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPageId = chapterPage.Id,
                Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                ModelFileId = customModelFile.Id,
                UpscalerVersion = "1.2.3",
                ExecutionSide = UpscaleExecutionSide.Worker,
                UpscaledAtUtc = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
                PreprocessedWidth = 1024,
                PreprocessedHeight = 1536,
                UpscaledWidth = 2048,
                UpscaledHeight = 3072,
                ScaleFactor = ScaleFactor.TwoX,
                MaxDimension = 2048,
                MaxDimensionSelected = true,
                MaxDimensionApplied = false,
                SmartDownscaleFactor = 0.75,
                // Identity + encoding snapshot: Avif stores as 0 (never NULL), so this row also
                // proves the migrator does not confuse the defined 0 with an unknown value.
                OutputEntryName = "第１話/001.avif",
                CompressionFormat = CompressionFormat.Avif,
                Quality = 85,
            }
        );
        context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapter.Id,
                ArchiveLength = 1234567890123,
                ArchiveLastWriteUtc = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                Status = ChapterUpscaleSyncStatus.LegacyMarker,
                LastAttemptUtc = new DateTime(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc),
                FailureCount = 2,
                LastFailureMessage = UnicodeTitle,
            }
        );

        await context.SaveChangesAsync(ct);
    }

    private static async Task AssertFidelityAsync(TestDatabase database, CancellationToken ct)
    {
        await using ApplicationDbContext context = await database.CreateContextAsync(
            ensureSchema: false,
            ct
        );

        FilteredImage image = await context.FilteredImages.SingleAsync(ct);
        Assert.Equal(ulong.MaxValue, image.PerceptualHash);
        Assert.Equal("page 😀.png", image.OriginalFileName);
        Assert.Equal(1234567890123, image.FileSizeBytes);
        Assert.Null(image.ThumbnailBase64);

        MergedChapterInfo merged = await context.MergedChapterInfos.SingleAsync(ct);
        Assert.Equal(2, merged.OriginalParts.Count);
        OriginalChapterPart part = merged.OriginalParts[0];
        Assert.Equal("part1.cbz", part.FileName);
        Assert.Equal("1.1", part.ChapterNumber);
        Assert.Equal(UnicodeTitle, part.Metadata.Series);
        Assert.Equal("第１話", part.Metadata.ChapterTitle);
        Assert.Equal(new[] { "001.png", "002.png" }, part.PageNames);
        Assert.Equal(0, part.StartPageIndex);
        Assert.Equal(1, part.EndPageIndex);
        Assert.Equal("<ComicInfo><Series>漫画</Series></ComicInfo>", part.OriginalComicInfoXml);

        List<UpscalerProfile> profiles = await context
            .UpscalerProfiles.IgnoreQueryFilters()
            .OrderBy(p => p.Name)
            .ToListAsync(ct);
        Assert.Equal(2, profiles.Count);
        Assert.Contains(profiles, p => p.Deleted);
        Assert.Contains(profiles, p => !p.Deleted);

        Manga manga = await context.MangaSeries.SingleAsync(ct);
        Assert.Equal(UnicodeTitle, manga.PrimaryTitle);
        Assert.Null(manga.Author);

        // Both model-file lookup identities survive the round trip: the custom row keeps its
        // reserved id and null Model, the shipped row keeps its deterministic enum identity.
        List<UpscaleModelFile> copiedFiles = await context
            .UpscaleModelFiles.OrderBy(f => f.Id)
            .ToListAsync(ct);
        Assert.Equal(2, copiedFiles.Count);
        UpscaleModelFile copiedCustom = copiedFiles.Single(f =>
            f.FileName == "4x_漫画_Ünïcode.onnx"
        );
        Assert.Equal(UpscalerMarkerSchemaLimits.CustomModelIdMinimum, copiedCustom.Id);
        Assert.Null(copiedCustom.Model);
        UpscaleModelFile copiedKnown = copiedFiles.Single(f =>
            f.FileName == UpscaleModelMapping.GetFileName(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k)
        );
        Assert.Equal((int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, copiedKnown.Id);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, copiedKnown.Model);

        // The page row keeps every value-converted and nullable column across both providers.
        ChapterPageUpscale page = await context
            .ChapterPageUpscales.Include(p => p.ChapterPage)
            .Include(p => p.ModelFile)
            .SingleAsync(ct);
        Assert.Equal(0, page.ChapterPage.PageIndex);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, page.Model);
        Assert.Equal(UpscaleExecutionSide.Worker, page.ExecutionSide);
        Assert.Equal(ScaleFactor.TwoX, page.ScaleFactor);
        Assert.Equal("1.2.3", page.UpscalerVersion);
        Assert.Equal("4x_漫画_Ünïcode.onnx", page.ModelFile!.FileName);
        Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc), page.UpscaledAtUtc);
        Assert.Equal(1000, page.ChapterPage.Width);
        Assert.Equal(1500, page.ChapterPage.Height);
        Assert.Equal(1024, page.PreprocessedWidth);
        Assert.Equal(1536, page.PreprocessedHeight);
        Assert.Equal(2048, page.UpscaledWidth);
        Assert.Equal(3072, page.UpscaledHeight);
        Assert.Equal(2048, page.MaxDimension);
        Assert.Equal(true, page.MaxDimensionSelected);
        Assert.Equal(false, page.MaxDimensionApplied);
        Assert.Equal(0.75, page.SmartDownscaleFactor);
        Assert.Equal(false, page.ChapterPage.IsGrayscale);
        Assert.Equal("第１話/001.jpg", page.ChapterPage.EntryName);
        Assert.Equal("第１話/001.avif", page.OutputEntryName);
        Assert.Equal(CompressionFormat.Avif, page.CompressionFormat);
        Assert.Equal(85, page.Quality);

        // The sync state keeps its status, archive fingerprint and failure bookkeeping.
        ChapterUpscaleSyncState sync = await context.ChapterUpscaleSyncStates.SingleAsync(ct);
        Assert.Equal(ChapterUpscaleSyncStatus.LegacyMarker, sync.Status);
        Assert.Equal(1234567890123, sync.ArchiveLength);
        Assert.Equal(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc), sync.ArchiveLastWriteUtc);
        Assert.Equal(new DateTime(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc), sync.LastAttemptUtc);
        Assert.Equal(2, sync.FailureCount);
        Assert.Equal(UnicodeTitle, sync.LastFailureMessage);
    }

    private static Task MigrateAsync(
        DatabaseProvider from,
        TestDatabase source,
        DatabaseProvider to,
        TestDatabase target,
        bool force,
        CancellationToken ct
    ) =>
        DataMigrator.MigrateAsync(
            new MigratorOptions(
                from,
                source.ConnectionString,
                to,
                target.ConnectionString,
                BatchSize: 500,
                Force: force,
                IncludeLogs: false,
                FromLogsConnection: null,
                ToLogsConnection: null
            ),
            _ => { },
            ct
        );
}
