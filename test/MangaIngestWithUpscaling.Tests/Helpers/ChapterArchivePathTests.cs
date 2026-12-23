using System.IO.Compression;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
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
using TestContext = Xunit.TestContext;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class ChapterArchivePathTests
{
    // A JPEG start-of-image, enough for the archive validator to count the entry as a page.
    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];

    [Fact]
    [Trait("Category", "Unit")]
    public void Relative_WhenTitleNeedsEscaping_EscapesTheSeriesDirectorySegment()
    {
        const string title = "Fate/stay night";
        // Guards the assertion below: a title the escaper leaves alone proves nothing here.
        Assert.NotEqual(title, PathEscaper.EscapeFileName(title));

        string relative = ChapterArchivePath.Relative(title, "Chapter 1.cbz");

        Assert.Equal(Path.Combine("Fate%2Fstay night", "Chapter 1.cbz"), relative);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RelativeKeepingFileName_WhenFileNameNeedsEscaping_KeepsItAsWritten()
    {
        const string fileName = "Chapter 1/2.cbz";
        Assert.NotEqual(fileName, PathEscaper.EscapeFileName(fileName));

        Assert.Equal(
            Path.Combine("Series", "Chapter 1%2F2.cbz"),
            ChapterArchivePath.Relative("Series", fileName)
        );
        // A name another component already wrote must not be re-spelled, or the row names no file.
        Assert.Equal(
            Path.Combine("Series", fileName),
            ChapterArchivePath.RelativeKeepingFileName("Series", fileName)
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [Trait("Category", "Unit")]
    public void UpscaledFullPath_WhenUpscaledLibraryPathMissing_ReturnsNull(string? upscaledRoot)
    {
        var library = new Library
        {
            NotUpscaledLibraryPath = "/library",
            UpscaledLibraryPath = upscaledRoot,
        };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = new Manga { PrimaryTitle = "Series", Library = library },
        };

        Assert.Null(chapter.UpscaledFullPath);
        Assert.Equal(
            Path.Combine("/library", "Series", "Chapter 1.cbz"),
            chapter.NotUpscaledFullPath
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void In_WhenStoredPathDisagreesWithTitle_ResolvesTheStoredPath()
    {
        // The state the raw-title bug leaves behind: the row points somewhere the title does not.
        var manga = new Manga { PrimaryTitle = "Fate/stay night" };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Fate", "stay night", "Chapter 1.cbz"),
            Manga = manga,
        };

        string path = ChapterArchivePath.In(chapter, "/library");

        Assert.Equal(Path.Combine("/library", "Fate", "stay night", "Chapter 1.cbz"), path);
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("\\server\\share\\chapter.cbz")]
    [InlineData("C:\\Windows\\chapter.cbz")]
    [InlineData("C:chapter.cbz")]
    [InlineData("../escape.cbz")]
    [InlineData("Series/../../escape.cbz")]
    [InlineData("Series\\..\\..\\escape.cbz")]
    [InlineData("Series/./chapter.cbz")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [Trait("Category", "Unit")]
    public void TryResolveForMutation_RejectsRootedTraversingAndEmptyRelativePaths(
        string? relativePath
    )
    {
        string root = Path.Combine(Path.GetTempPath(), "miwu-chapter-path-mutation-root");

        bool resolved = ChapterArchivePath.TryResolveForMutation(
            root,
            relativePath!,
            out string fullPath,
            out string error
        );

        Assert.False(resolved);
        Assert.Equal(string.Empty, fullPath);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [Trait("Category", "Unit")]
    public void TryResolveForMutation_RejectsMissingLibraryRoot(string? libraryRoot)
    {
        bool resolved = ChapterArchivePath.TryResolveForMutation(
            libraryRoot!,
            Path.Combine("Series", "chapter.cbz"),
            out string fullPath,
            out string error
        );

        Assert.False(resolved);
        Assert.Equal(string.Empty, fullPath);
        Assert.Contains("root", error);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryResolveForMutation_WhenValidNesting_ResolvesCanonicalFullPath()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "miwu-chapter-path-valid-" + Guid.NewGuid().ToString("N")
        );
        string relative = Path.Combine("Series", "Chapter 1.cbz");

        bool resolved = ChapterArchivePath.TryResolveForMutation(
            root,
            relative,
            out string fullPath,
            out string error
        );

        Assert.True(resolved, error);
        Assert.Equal(string.Empty, error);
        Assert.Equal(Path.Combine(root, relative), fullPath);
        Assert.True(Path.IsPathFullyQualified(fullPath));

        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = relative,
            Manga = new Manga { PrimaryTitle = "Series" },
        };
        bool chapterResolved = ChapterArchivePath.TryResolveForMutation(
            chapter,
            root,
            out string chapterFullPath,
            out string chapterError
        );
        Assert.True(chapterResolved, chapterError);
        Assert.Equal(fullPath, chapterFullPath);

        string throwingPath = ChapterArchivePath.ResolveForMutation(chapter, root);
        Assert.Equal(fullPath, throwingPath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryResolveForMutation_WhenChapterRowEscapesRoot_Rejects()
    {
        string root = Path.Combine(Path.GetTempPath(), "miwu-chapter-path-escape-root");
        var chapter = new Chapter
        {
            FileName = "chapter.cbz",
            RelativePath = Path.Combine("..", "outside.cbz"),
            Manga = new Manga { PrimaryTitle = "Series" },
        };

        bool resolved = ChapterArchivePath.TryResolveForMutation(
            chapter,
            root,
            out string fullPath,
            out string error
        );

        Assert.False(resolved);
        Assert.Equal(string.Empty, fullPath);
        Assert.Contains("..", error);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ResolveForMutation_WhenRelativePathIsRooted_ThrowsInvalidOperationException()
    {
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            ChapterArchivePath.ResolveForMutation("/library", "/etc/passwd")
        );

        Assert.Contains("rooted", ex.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Ingest_AndOrphanRelocation_ForSameTitle_ProduceSameRelativePath()
    {
        const string title = "Fate/stay night";
        const string fileName = "Chapter 1.cbz";
        Assert.NotEqual(title, PathEscaper.EscapeFileName(title));

        string ingestedRelativePath = await RunIngestAsync(title, fileName);
        string relocatedRelativePath = await RunOrphanRelocationAsync(title, fileName);

        Assert.Equal(ingestedRelativePath, relocatedRelativePath);
        Assert.Equal(Path.Combine("Fate%2Fstay night", fileName), ingestedRelativePath);
    }

    /// <summary>
    /// Runs a real ingest of one archive into a fresh library and returns the relative path it
    /// stored for the new chapter.
    /// </summary>
    private static async Task<string> RunIngestAsync(string title, string fileName)
    {
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext db = await database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        string tempRoot = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var library = new Library
            {
                Name = "IngestLib",
                IngestPaths = [new LibraryIngestPath { Path = Path.Combine(tempRoot, "ingest") }],
                NotUpscaledLibraryPath = Path.Combine(tempRoot, "regular"),
                UpscaledLibraryPath = Path.Combine(tempRoot, "upscaled"),
                UpscaleOnIngest = false,
                StripDetectionMode = StripDetectionMode.None,
            };
            Directory.CreateDirectory(library.IngestPaths[0].Path);
            Directory.CreateDirectory(library.NotUpscaledLibraryPath);
            Directory.CreateDirectory(library.UpscaledLibraryPath);
            db.Libraries.Add(library);

            var manga = new Manga { PrimaryTitle = title, Library = library };
            db.MangaSeries.Add(manga);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            (IngestProcessor processor, IngestMocks mocks) = BuildIngestProcessor(db);
            mocks
                .ChapterProcessing.DetectUpscaledFileAsync(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
            mocks
                .ChapterProcessing.GetOrCreateMangaSeriesAsync(
                    Arg.Any<Library>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(Task.FromResult(manga));

            var foundChapter = new FoundChapter(
                fileName,
                Path.Combine("Source", fileName),
                ChapterStorageType.Cbz,
                new ExtractedMetadata(title, "Chapter 1", "1")
            );
            mocks
                .ChapterRecognition.FindAllChaptersAt(
                    library.IngestPaths[0].Path,
                    library.FilterRules,
                    Arg.Any<CancellationToken>()
                )
                .Returns(new List<FoundChapter> { foundChapter }.ToAsyncEnumerable());
            mocks
                .Renaming.ApplyRenameRules(Arg.Any<FoundChapter>(), library.RenameRules)
                .Returns(ci => (FoundChapter)ci[0]!);
            mocks
                .Cbz.ConvertToCbz(Arg.Any<FoundChapter>(), library.IngestPaths[0].Path)
                .Returns(ci => (FoundChapter)ci[0]!);

            await CreateArchiveAsync(
                Path.Combine(library.IngestPaths[0].Path, foundChapter.RelativePath)
            );

            await processor.ProcessAsync(library, TestContext.Current.CancellationToken);

            Chapter chapter = Assert.Single(
                await db
                    .Chapters.Include(c => c.Manga)
                    .ToListAsync(TestContext.Current.CancellationToken)
            );
            return chapter.RelativePath;
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    /// <summary>
    /// Runs the integrity checker over a library holding one orphaned archive and returns the
    /// relative path the repair stored for the chapter it created.
    /// </summary>
    private static async Task<string> RunOrphanRelocationAsync(string title, string fileName)
    {
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext db = await database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        string tempRoot = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var library = new Library
            {
                Name = "RepairLib",
                NotUpscaledLibraryPath = tempRoot,
                IngestPaths = [new LibraryIngestPath { Path = tempRoot }],
            };
            db.Libraries.Add(library);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var manga = new Manga { PrimaryTitle = title, Library = library };
            db.MangaSeries.Add(manga);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            string orphanedPath = Path.Combine(tempRoot, "Wrong Place", fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(orphanedPath)!);
            await CreateArchiveAsync(orphanedPath);

            var chapterRecognition = Substitute.For<IChapterInIngestRecognitionService>();
            chapterRecognition
                .FindAllChaptersAt(tempRoot, null, Arg.Any<CancellationToken>())
                .Returns(
                    new List<FoundChapter>
                    {
                        new(
                            fileName,
                            Path.GetRelativePath(tempRoot, orphanedPath),
                            ChapterStorageType.Cbz,
                            new ExtractedMetadata(title, "Chapter 1", "1")
                        ),
                    }.ToAsyncEnumerable()
                );

            var metadataHandling = Substitute.For<IMetadataHandlingService>();
            metadataHandling
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata(title, "Chapter 1", "1")));

            var checker = new LibraryIntegrityChecker(
                db,
                new SingleDatabaseContextFactory(database),
                metadataHandling,
                chapterRecognition,
                new ChapterProcessingService(
                    db,
                    Substitute.For<IUpscalerJsonHandlingService>(),
                    Substitute.For<IFileSystem>(),
                    Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
                    NullLogger<ChapterProcessingService>.Instance
                ),
                Substitute.For<ITaskQueue>(),
                Substitute.For<ICbzConverter>(),
                NullLogger<LibraryIntegrityChecker>.Instance,
                Options.Create(new IntegrityCheckerConfig { MaxParallelism = 1 }),
                Substitute.For<ISplitProcessingCoordinator>(),
                new SplitProcessingStateManager(
                    new SingleDatabaseContextFactory(database),
                    NullLogger<SplitProcessingStateManager>.Instance
                ),
                Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
            );

            await checker.CheckIntegrity(library, TestContext.Current.CancellationToken);

            Chapter chapter = Assert.Single(
                await db
                    .Chapters.Include(c => c.Manga)
                    .ToListAsync(TestContext.Current.CancellationToken)
            );
            return chapter.RelativePath;
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    private sealed record IngestMocks(
        IChapterInIngestRecognitionService ChapterRecognition,
        ILibraryRenamingService Renaming,
        ICbzConverter Cbz,
        IChapterProcessingService ChapterProcessing
    );

    private static (IngestProcessor Processor, IngestMocks Mocks) BuildIngestProcessor(
        ApplicationDbContext db
    )
    {
        var chapterRecognition = Substitute.For<IChapterInIngestRecognitionService>();
        var renaming = Substitute.For<ILibraryRenamingService>();
        var cbz = Substitute.For<ICbzConverter>();
        var chapterProcessingService = Substitute.For<IChapterProcessingService>();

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
            Substitute.For<ILogger<IngestProcessor>>(),
            taskQueue,
            Substitute.For<IMetadataHandlingService>(),
            Substitute.For<IFileSystem>(),
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IChapterPartMerger>(),
            Substitute.For<IChapterMergeCoordinator>(),
            processor,
            distributedProcessor,
            Substitute.For<IImageFilterService>(),
            chapterProcessingService,
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<IngestProcessor>>()
        );

        return (
            ingest,
            new IngestMocks(chapterRecognition, renaming, cbz, chapterProcessingService)
        );
    }

    private static async Task CreateArchiveAsync(string archivePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await using FileStream file = new(archivePath, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry("001.jpg");
        await using Stream entryStream = entry.Open();
        await entryStream.WriteAsync(JpegHeader, TestContext.Current.CancellationToken);
    }

    private sealed class SingleDatabaseContextFactory(TestDatabase database)
        : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => database.CreateContext();

        public Task<ApplicationDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default
        )
        {
            return database.CreateContextAsync(cancellationToken);
        }
    }
}
