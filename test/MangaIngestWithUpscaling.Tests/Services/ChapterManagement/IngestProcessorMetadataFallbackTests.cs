using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
/// End-to-end ingest metadata resolution: ComicInfo wins, the path is the fallback, and a file that
/// exposes neither is left untouched. These tests use the real recognition and metadata services, so
/// the chain actually runs; the existing IngestProcessor tests substitute recognition.
/// </summary>
public class IngestProcessorMetadataFallbackTests : IAsyncDisposable
{
    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];

    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly string _tempRoot;
    private readonly ILogger<ChapterInIngestRecognitionService> _recognitionLogger;
    private readonly MetadataHandlingService _metadata;

    public IngestProcessorMetadataFallbackTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "ingest_metadata_fallback_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_tempRoot);
        _recognitionLogger = Substitute.For<ILogger<ChapterInIngestRecognitionService>>();
        _metadata = new MetadataHandlingService(NullLogger<MetadataHandlingService>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, true);
            }
            catch { }
        }
    }

    private sealed record IngestSetup(
        IngestProcessor Processor,
        IChapterProcessingService ChapterProcessing,
        ILogger<IngestProcessor> Logger
    );

    private IngestSetup BuildIngestProcessor(ApplicationDbContext db)
    {
        var chapterRecognition = new ChapterInIngestRecognitionService(
            _metadata,
            Substitute.For<ILibraryFilteringService>(),
            _recognitionLogger
        );
        var renaming = Substitute.For<ILibraryRenamingService>();
        var cbz = Substitute.For<ICbzConverter>();
        renaming
            .ApplyRenameRules(Arg.Any<FoundChapter>(), Arg.Any<IReadOnlyList<LibraryRenameRule>>())
            .Returns(ci => (FoundChapter)ci[0]!);
        cbz.ConvertToCbz(Arg.Any<FoundChapter>(), Arg.Any<string>())
            .Returns(ci => (FoundChapter)ci[0]!);
        var logger = Substitute.For<ILogger<IngestProcessor>>();
        var fs = Substitute.For<IFileSystem>();
        var changedNotifier = Substitute.For<IChapterChangedNotifier>();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var mergeCoordinator = Substitute.For<IChapterMergeCoordinator>();
        var imageFilter = Substitute.For<IImageFilterService>();
        var chapterProcessingService = Substitute.For<IChapterProcessingService>();
        var splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddScoped<IQueueCleanup, QueueCleanup>();
        ServiceProvider provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var taskQueue = new TaskQueue(scopeFactory, Substitute.For<ILogger<TaskQueue>>());
        var processor = new UpscaleTaskProcessor(
            taskQueue,
            scopeFactory,
            Options.Create(new UpscalerConfig { RemoteOnly = true }),
            Substitute.For<ILogger<UpscaleTaskProcessor>>(),
            Substitute.For<ITaskPersistenceService>(),
            new PreprocessedInputCache(),
            Substitute.For<IQuietHoursGate>()
        );
        var distributedProcessor = Substitute.For<DistributedUpscaleTaskProcessor>(
            taskQueue,
            scopeFactory,
            Options.Create(new UpscalerConfig { RemoteOnly = true }),
            Substitute.For<ILogger<DistributedUpscaleTaskProcessor>>(),
            Substitute.For<ITaskPersistenceService>()
        );

        var ingest = new IngestProcessor(
            db,
            chapterRecognition,
            renaming,
            cbz,
            logger,
            taskQueue,
            _metadata,
            fs,
            changedNotifier,
            chapterPartMerger,
            mergeCoordinator,
            processor,
            distributedProcessor,
            imageFilter,
            chapterProcessingService,
            splitCoordinator,
            Substitute.For<IStringLocalizer<IngestProcessor>>()
        );

        return new IngestSetup(ingest, chapterProcessingService, logger);
    }

    private Library CreateLibrary(string name)
    {
        var lib = new Library
        {
            Name = name,
            IngestPaths =
            [
                new LibraryIngestPath { Path = Path.Combine(_tempRoot, name, "ingest") },
            ],
            NotUpscaledLibraryPath = Path.Combine(_tempRoot, name, "regular"),
            UpscaledLibraryPath = Path.Combine(_tempRoot, name, "upscaled"),
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        Directory.CreateDirectory(lib.IngestPaths[0].Path);
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath);
        return lib;
    }

    private static void ConfigureIdentityConversion(IngestSetup setup)
    {
        setup
            .ChapterProcessing.DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenCbzInSeriesFolderHasNoComicInfo_DerivesAndIngests()
    {
        await using ApplicationDbContext db = _testDb.Context;
        IngestSetup setup = BuildIngestProcessor(db);

        Library lib = CreateLibrary("DerivedLib");
        db.Libraries.Add(lib);
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        ConfigureIdentityConversion(setup);
        setup
            .ChapterProcessing.GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));

        string archivePath = Path.Combine(lib.IngestPaths[0].Path, "Series", "Chapter 5.cbz");
        await CreateArchiveAsync(archivePath, ("001.jpg", JpegHeader));

        await setup.Processor.ProcessAsync(lib, TestContext.Current.CancellationToken);

        Chapter chapter = Assert.Single(
            await db
                .Chapters.Include(c => c.Manga)
                .ToListAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal("Chapter 5.cbz", chapter.FileName);
        Assert.Equal(Path.Combine("Series", "Chapter 5.cbz"), chapter.RelativePath);
        Assert.Equal("Series", chapter.Manga.PrimaryTitle);
        _ = setup
            .ChapterProcessing.Received(1)
            .GetOrCreateMangaSeriesAsync(lib, "Series", "Series", Arg.Any<CancellationToken>());
        // Derivation succeeds, so the archive leaves with the ComicInfo it would have had.
        ComicInfoReadResult written = await _metadata.ReadComicInfoAsync(archivePath);
        Assert.True(written.HasComicInfo);
        Assert.Equal(new ExtractedMetadata("Series", "Chapter 5", "5"), written.Metadata);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenCbzHasValidComicInfo_UsesComicInfoNotPath()
    {
        await using ApplicationDbContext db = _testDb.Context;
        IngestSetup setup = BuildIngestProcessor(db);

        Library lib = CreateLibrary("ComicInfoWinsLib");
        db.Libraries.Add(lib);
        var manga = new Manga { PrimaryTitle = "ComicSeries", Library = lib };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        ConfigureIdentityConversion(setup);
        setup
            .ChapterProcessing.GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));

        // Path would produce PathSeries/PathChapter; ComicInfo must override it.
        string archivePath = Path.Combine(lib.IngestPaths[0].Path, "PathSeries", "PathChapter.cbz");
        await CreateArchiveAsync(
            archivePath,
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Title>ComicTitle</Title><Series>ComicSeries</Series><Number>7</Number></ComicInfo>"
                )
            ),
            ("001.jpg", JpegHeader)
        );

        await setup.Processor.ProcessAsync(lib, TestContext.Current.CancellationToken);

        Chapter chapter = Assert.Single(
            await db
                .Chapters.Include(c => c.Manga)
                .ToListAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal("PathChapter.cbz", chapter.FileName);
        Assert.Equal(Path.Combine("ComicSeries", "PathChapter.cbz"), chapter.RelativePath);
        Assert.Equal("ComicSeries", chapter.Manga.PrimaryTitle);
        _ = setup
            .ChapterProcessing.Received(1)
            .GetOrCreateMangaSeriesAsync(
                lib,
                "ComicSeries",
                "ComicSeries",
                Arg.Any<CancellationToken>()
            );
        // The usable ComicInfo is left exactly as it was.
        ComicInfoReadResult written = await _metadata.ReadComicInfoAsync(archivePath);
        Assert.Equal(new ExtractedMetadata("ComicSeries", "ComicTitle", "7"), written.Metadata);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenCbzIsInIngestRootWithoutComicInfo_IngestsNothingAndLeavesFileUntouched()
    {
        await using ApplicationDbContext db = _testDb.Context;
        IngestSetup setup = BuildIngestProcessor(db);

        Library lib = CreateLibrary("RootIgnoredLib");
        db.Libraries.Add(lib);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        ConfigureIdentityConversion(setup);

        string archivePath = Path.Combine(lib.IngestPaths[0].Path, "Chapter 1.cbz");
        await CreateArchiveAsync(archivePath, ("001.jpg", JpegHeader));
        byte[] originalBytes = await File.ReadAllBytesAsync(
            archivePath,
            TestContext.Current.CancellationToken
        );

        await setup.Processor.ProcessAsync(lib, TestContext.Current.CancellationToken);

        Assert.Empty(await db.Chapters.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await db.MangaSeries.ToListAsync(TestContext.Current.CancellationToken));
        _ = setup
            .ChapterProcessing.DidNotReceive()
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
        Assert.True(File.Exists(archivePath));
        Assert.False(File.Exists(archivePath + ".rejected"));
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(archivePath, TestContext.Current.CancellationToken)
        );
        _recognitionLogger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("ignored 1 file(s)")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenCbzFailsMetadataAndPageGates_ReportsMetadataOnlyAndNeverRenames()
    {
        await using ApplicationDbContext db = _testDb.Context;
        IngestSetup setup = BuildIngestProcessor(db);

        Library lib = CreateLibrary("BothGatesLib");
        db.Libraries.Add(lib);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        ConfigureIdentityConversion(setup);

        // Zero-length page: the page-content gate would reject and rename this if it ever saw it.
        string archivePath = Path.Combine(lib.IngestPaths[0].Path, "Chapter 1.cbz");
        await CreateArchiveAsync(archivePath, ("001.jpg", []));

        await setup.Processor.ProcessAsync(lib, TestContext.Current.CancellationToken);

        // The metadata chain runs at recognition, before the page gate, so it wins and the page gate
        // never renames or reports the file.
        Assert.True(File.Exists(archivePath));
        Assert.False(File.Exists(archivePath + ".rejected"));
        _recognitionLogger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("ignored 1 file(s)")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        setup
            .Logger.DidNotReceive()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("no usable image pages")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        Assert.Empty(await db.Chapters.ToListAsync(TestContext.Current.CancellationToken));
    }

    private static async Task CreateArchiveAsync(
        string archivePath,
        params (string Name, byte[] Content)[] entries
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await using FileStream file = new(archivePath, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            await using Stream entryStream = entry.Open();
            await entryStream.WriteAsync(content, TestContext.Current.CancellationToken);
        }
    }
}
