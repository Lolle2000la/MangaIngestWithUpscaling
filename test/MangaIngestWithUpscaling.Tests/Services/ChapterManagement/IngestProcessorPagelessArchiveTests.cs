using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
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
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

public class IngestProcessorPagelessArchiveTests : IAsyncDisposable
{
    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];

    private static readonly byte[] PngHeader =
    [
        0x89,
        0x50,
        0x4E,
        0x47,
        0x0D,
        0x0A,
        0x1A,
        0x0A,
        0x00,
        0x00,
        0x00,
        0x0D,
    ];

    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly string _tempRoot;

    public IngestProcessorPagelessArchiveTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "ingest_pageless_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_tempRoot);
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
        IChapterInIngestRecognitionService ChapterRecognition,
        ILibraryRenamingService Renaming,
        ICbzConverter Cbz,
        IChapterProcessingService ChapterProcessing,
        ILogger<IngestProcessor> Logger
    );

    private static IngestSetup BuildIngestProcessor(ApplicationDbContext db)
    {
        var chapterRecognition = Substitute.For<IChapterInIngestRecognitionService>();
        var renaming = Substitute.For<ILibraryRenamingService>();
        var cbz = Substitute.For<ICbzConverter>();
        var logger = Substitute.For<ILogger<IngestProcessor>>();
        var metadata = Substitute.For<IMetadataHandlingService>();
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
            metadata,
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

        return new IngestSetup(
            ingest,
            chapterRecognition,
            renaming,
            cbz,
            chapterProcessingService,
            logger
        );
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenArchiveHasNoUsablePages_RejectsAndRenamesAndCreatesNoChapter()
    {
        await using ApplicationDbContext db = _testDb.Context;
        IngestSetup setup = BuildIngestProcessor(db);

        var lib = new Library
        {
            Name = "PagelessLib",
            IngestPaths = [new LibraryIngestPath { Path = Path.Combine(_tempRoot, "ingest") }],
            NotUpscaledLibraryPath = Path.Combine(_tempRoot, "regular"),
            UpscaledLibraryPath = Path.Combine(_tempRoot, "upscaled"),
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        Directory.CreateDirectory(lib.IngestPaths[0].Path);
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath);
        db.Libraries.Add(lib);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        setup
            .ChapterProcessing.DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
        setup
            .ChapterProcessing.GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));

        var foundChapter = new FoundChapter(
            "Chapter 1.cbz",
            Path.Combine("Series", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );

        setup
            .ChapterRecognition.FindAllChaptersAt(
                lib.IngestPaths[0].Path,
                lib.FilterRules,
                Arg.Any<CancellationToken>()
            )
            .Returns(new List<FoundChapter> { foundChapter }.ToAsyncEnumerable());
        setup
            .Renaming.ApplyRenameRules(Arg.Any<FoundChapter>(), lib.RenameRules)
            .Returns(ci => (FoundChapter)ci[0]!);
        setup
            .Cbz.ConvertToCbz(Arg.Any<FoundChapter>(), lib.IngestPaths[0].Path)
            .Returns(ci => (FoundChapter)ci[0]!);

        string archivePath = Path.Combine(lib.IngestPaths[0].Path, foundChapter.RelativePath);
        await CreateArchiveAsync(
            archivePath,
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ("001.jpg", [])
        );

        await setup.Processor.ProcessAsync(lib, TestContext.Current.CancellationToken);

        Assert.False(File.Exists(archivePath));
        Assert.True(File.Exists(archivePath + ".rejected"));
        Assert.Empty(await db.Chapters.ToListAsync(TestContext.Current.CancellationToken));
        setup
            .Logger.Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("no usable image pages")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenArchiveHasGoodPagesAndOneZeroBytePage_StillCreatesChapter()
    {
        await using ApplicationDbContext db = _testDb.Context;
        IngestSetup setup = BuildIngestProcessor(db);

        var lib = new Library
        {
            Name = "PartiallyBadLib",
            IngestPaths = [new LibraryIngestPath { Path = Path.Combine(_tempRoot, "ingest2") }],
            NotUpscaledLibraryPath = Path.Combine(_tempRoot, "regular2"),
            UpscaledLibraryPath = Path.Combine(_tempRoot, "upscaled2"),
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        Directory.CreateDirectory(lib.IngestPaths[0].Path);
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath);
        db.Libraries.Add(lib);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        setup
            .ChapterProcessing.DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
        setup
            .ChapterProcessing.GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));

        var foundChapter = new FoundChapter(
            "Chapter 2.cbz",
            Path.Combine("Series", "Chapter 2.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 2", "2")
        );

        setup
            .ChapterRecognition.FindAllChaptersAt(
                lib.IngestPaths[0].Path,
                lib.FilterRules,
                Arg.Any<CancellationToken>()
            )
            .Returns(new List<FoundChapter> { foundChapter }.ToAsyncEnumerable());
        setup
            .Renaming.ApplyRenameRules(Arg.Any<FoundChapter>(), lib.RenameRules)
            .Returns(ci => (FoundChapter)ci[0]!);
        setup
            .Cbz.ConvertToCbz(Arg.Any<FoundChapter>(), lib.IngestPaths[0].Path)
            .Returns(ci => (FoundChapter)ci[0]!);

        string archivePath = Path.Combine(lib.IngestPaths[0].Path, foundChapter.RelativePath);
        await CreateArchiveAsync(
            archivePath,
            ("001.jpg", JpegHeader),
            ("002.png", PngHeader),
            ("003.jpg", [])
        );

        await setup.Processor.ProcessAsync(lib, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(archivePath));
        Assert.False(File.Exists(archivePath + ".rejected"));
        Chapter chapter = Assert.Single(
            await db.Chapters.ToListAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal("Chapter 2.cbz", chapter.FileName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenRejectedFileAlreadyExists_PreservesEarlierRejectionAndUsesNewSuffix()
    {
        await using ApplicationDbContext db = _testDb.Context;
        IngestSetup setup = BuildIngestProcessor(db);

        var lib = new Library
        {
            Name = "RepeatRejectLib",
            IngestPaths = [new LibraryIngestPath { Path = Path.Combine(_tempRoot, "ingest3") }],
            NotUpscaledLibraryPath = Path.Combine(_tempRoot, "regular3"),
            UpscaledLibraryPath = Path.Combine(_tempRoot, "upscaled3"),
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        Directory.CreateDirectory(lib.IngestPaths[0].Path);
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath);
        db.Libraries.Add(lib);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        setup
            .ChapterProcessing.DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
        setup
            .ChapterProcessing.GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));

        var foundChapter = new FoundChapter(
            "Chapter 4.cbz",
            Path.Combine("Series", "Chapter 4.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 4", "4")
        );

        setup
            .ChapterRecognition.FindAllChaptersAt(
                lib.IngestPaths[0].Path,
                lib.FilterRules,
                Arg.Any<CancellationToken>()
            )
            .Returns(new List<FoundChapter> { foundChapter }.ToAsyncEnumerable());
        setup
            .Renaming.ApplyRenameRules(Arg.Any<FoundChapter>(), lib.RenameRules)
            .Returns(ci => (FoundChapter)ci[0]!);
        setup
            .Cbz.ConvertToCbz(Arg.Any<FoundChapter>(), lib.IngestPaths[0].Path)
            .Returns(ci => (FoundChapter)ci[0]!);

        string archivePath = Path.Combine(lib.IngestPaths[0].Path, foundChapter.RelativePath);
        await CreateArchiveAsync(
            archivePath,
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ("001.jpg", [])
        );
        // A previously rejected artifact must be preserved; the operator may be repairing it.
        await File.WriteAllTextAsync(
            archivePath + ".rejected",
            "earlier rejection",
            TestContext.Current.CancellationToken
        );

        await setup.Processor.ProcessAsync(lib, TestContext.Current.CancellationToken);

        string suffixedRejectedPath = archivePath + ".rejected.2";
        Assert.False(File.Exists(archivePath));
        Assert.True(File.Exists(archivePath + ".rejected"));
        Assert.True(File.Exists(suffixedRejectedPath));
        Assert.Equal(
            "earlier rejection",
            await File.ReadAllTextAsync(
                archivePath + ".rejected",
                TestContext.Current.CancellationToken
            )
        );
        // Neither rejected name ends in .cbz, so the recursive scan cannot pick either up again.
        Assert.False(Path.GetFileName(archivePath + ".rejected").EndsWith(".cbz"));
        Assert.False(Path.GetFileName(suffixedRejectedPath).EndsWith(".cbz"));
        Assert.Empty(await db.Chapters.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenArchiveCannotBeRead_DoesNotRenameAndStillCreatesChapter()
    {
        await using ApplicationDbContext db = _testDb.Context;
        IngestSetup setup = BuildIngestProcessor(db);

        var lib = new Library
        {
            Name = "UnreadableLib",
            IngestPaths = [new LibraryIngestPath { Path = Path.Combine(_tempRoot, "ingest5") }],
            NotUpscaledLibraryPath = Path.Combine(_tempRoot, "regular5"),
            UpscaledLibraryPath = Path.Combine(_tempRoot, "upscaled5"),
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        Directory.CreateDirectory(lib.IngestPaths[0].Path);
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath);
        db.Libraries.Add(lib);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        setup
            .ChapterProcessing.DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
        setup
            .ChapterProcessing.GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));

        var foundChapter = new FoundChapter(
            "Chapter 6.cbz",
            Path.Combine("Series", "Chapter 6.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 6", "6")
        );

        setup
            .ChapterRecognition.FindAllChaptersAt(
                lib.IngestPaths[0].Path,
                lib.FilterRules,
                Arg.Any<CancellationToken>()
            )
            .Returns(new List<FoundChapter> { foundChapter }.ToAsyncEnumerable());
        setup
            .Renaming.ApplyRenameRules(Arg.Any<FoundChapter>(), lib.RenameRules)
            .Returns(ci => (FoundChapter)ci[0]!);
        setup
            .Cbz.ConvertToCbz(Arg.Any<FoundChapter>(), lib.IngestPaths[0].Path)
            .Returns(ci => (FoundChapter)ci[0]!);

        string archivePath = Path.Combine(lib.IngestPaths[0].Path, foundChapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await File.WriteAllTextAsync(
            archivePath,
            "not a zip archive",
            TestContext.Current.CancellationToken
        );

        await setup.Processor.ProcessAsync(lib, TestContext.Current.CancellationToken);

        // Fail open: an archive we could not read is not evidence of emptiness and must not be
        // quarantined; the pre-existing behaviour (a Chapter row) stands.
        Assert.True(File.Exists(archivePath));
        Assert.False(File.Exists(archivePath + ".rejected"));
        Chapter chapter = Assert.Single(
            await db.Chapters.ToListAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal("Chapter 6.cbz", chapter.FileName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenFolderSourceHasNoUsablePages_DoesNotRenameAndStillCreatesChapter()
    {
        await using ApplicationDbContext db = _testDb.Context;
        IngestSetup setup = BuildIngestProcessor(db);

        var lib = new Library
        {
            Name = "FolderSourceLib",
            IngestPaths = [new LibraryIngestPath { Path = Path.Combine(_tempRoot, "ingest4") }],
            NotUpscaledLibraryPath = Path.Combine(_tempRoot, "regular4"),
            UpscaledLibraryPath = Path.Combine(_tempRoot, "upscaled4"),
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        Directory.CreateDirectory(lib.IngestPaths[0].Path);
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath);
        db.Libraries.Add(lib);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        setup
            .ChapterProcessing.DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
        setup
            .ChapterProcessing.GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));

        var folderChapter = new FoundChapter(
            "Chapter 5",
            Path.Combine("Series", "Chapter 5"),
            ChapterStorageType.Folder,
            new ExtractedMetadata("Series", "Chapter 5", "5")
        );

        setup
            .ChapterRecognition.FindAllChaptersAt(
                lib.IngestPaths[0].Path,
                lib.FilterRules,
                Arg.Any<CancellationToken>()
            )
            .Returns(new List<FoundChapter> { folderChapter }.ToAsyncEnumerable());
        setup
            .Renaming.ApplyRenameRules(Arg.Any<FoundChapter>(), lib.RenameRules)
            .Returns(ci => (FoundChapter)ci[0]!);
        setup
            .Cbz.ConvertToCbz(Arg.Any<FoundChapter>(), lib.IngestPaths[0].Path)
            .Returns(
                new FoundChapter(
                    "Chapter 5.cbz",
                    Path.Combine("Series", "Chapter 5.cbz"),
                    ChapterStorageType.Cbz,
                    folderChapter.Metadata
                )
            );

        // The converter's derived archive is what the validator sees; the source folder itself is
        // what the scanner keeps enumerating.
        string derivedArchivePath = Path.Combine(
            lib.IngestPaths[0].Path,
            "Series",
            "Chapter 5.cbz"
        );
        await CreateArchiveAsync(
            derivedArchivePath,
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ("001.jpg", [])
        );

        await setup.Processor.ProcessAsync(lib, TestContext.Current.CancellationToken);

        // No rename: renaming the derived archive would not stop the next sweep from re-converting
        // the still-present source folder, so this case keeps the pre-existing behaviour.
        Assert.True(File.Exists(derivedArchivePath));
        Assert.False(File.Exists(derivedArchivePath + ".rejected"));
        Chapter chapter = Assert.Single(
            await db.Chapters.ToListAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal("Chapter 5", chapter.FileName);
        setup
            .Logger.Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("source is a folder")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }
}
