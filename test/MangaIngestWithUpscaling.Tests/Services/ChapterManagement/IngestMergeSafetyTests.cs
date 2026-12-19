using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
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
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
///     Pins the ingest-merge safety contract: input parts are deleted only after the database save,
///     a failed save leaves every input intact, and an internal symlink to a protected library
///     original is refused rather than deleted.
/// </summary>
public class IngestMergeSafetyTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _ingestRoot;

    public IngestMergeSafetyTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory().FullName;
        _notUpscaledRoot = Path.Combine(_root, "regular");
        _ingestRoot = Path.Combine(_root, "ingest");
        Directory.CreateDirectory(Path.Combine(_notUpscaledRoot, "Series"));
        Directory.CreateDirectory(Path.Combine(_ingestRoot, "Series"));
        using ApplicationDbContext schema = _database.CreateContext();
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IngestMerge_AfterSaveSucceeds_DeletesConsumedInputParts()
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        (Library library, Manga manga) = await SeedLibraryAsync(context);
        ApplicationDbContext db = context;
        var recognition = Substitute.For<IChapterInIngestRecognitionService>();
        var renaming = Substitute.For<ILibraryRenamingService>();
        var cbz = Substitute.For<ICbzConverter>();
        var metadata = Substitute.For<IMetadataHandlingService>();
        var fs = Substitute.For<IFileSystem>();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var processing = Substitute.For<IChapterProcessingService>();
        IngestProcessor processor = CreateProcessor(
            db,
            recognition,
            renaming,
            cbz,
            metadata,
            fs,
            chapterPartMerger,
            processing
        );

        string partOnePath = Path.Combine(_ingestRoot, "Series", "Chapter 1.1.cbz");
        string partTwoPath = Path.Combine(_ingestRoot, "Series", "Chapter 1.2.cbz");
        await File.WriteAllTextAsync(
            partOnePath,
            "ingest-part-one",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            partTwoPath,
            "ingest-part-two",
            TestContext.Current.CancellationToken
        );
        string mergedPath = Path.Combine(_notUpscaledRoot, "Series", "Chapter 1.cbz");
        await File.WriteAllTextAsync(
            mergedPath,
            "merged-output",
            TestContext.Current.CancellationToken
        );

        StubIngestDependencies(
            recognition,
            renaming,
            cbz,
            processing,
            library,
            manga,
            [PartChapter("Chapter 1.1.cbz", "1.1"), PartChapter("Chapter 1.2.cbz", "1.2")],
            chapterPartMerger
        );

        await processor.ProcessAsync(library, TestContext.Current.CancellationToken);

        Assert.False(File.Exists(partOnePath));
        Assert.False(File.Exists(partTwoPath));
        Assert.True(File.Exists(mergedPath));
        Assert.Equal(1, await db.Chapters.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(
            1,
            await db.MergedChapterInfos.CountAsync(TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IngestMerge_WhenSaveChangesFails_PreservesOriginalPartsAndNoMergedRows()
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        (Library seededLibrary, Manga seededManga) = await SeedLibraryAsync(context);
        await using var throwing = new ThrowingSaveContext(_database.CreateOptions());
        ThrowingSaveContext db = throwing;
        Library library = await db
            .Libraries.Include(l => l.IngestPaths)
            .Include(l => l.FilterRules)
            .Include(l => l.RenameRules)
            .Include(l => l.FilteredImages)
            .Include(l => l.UpscalerProfile)
            .SingleAsync(l => l.Id == seededLibrary.Id, TestContext.Current.CancellationToken);
        Manga manga = await db
            .MangaSeries.Include(m => m.Chapters)
            .SingleAsync(m => m.Id == seededManga.Id, TestContext.Current.CancellationToken);
        var recognition = Substitute.For<IChapterInIngestRecognitionService>();
        var renaming = Substitute.For<ILibraryRenamingService>();
        var cbz = Substitute.For<ICbzConverter>();
        var metadata = Substitute.For<IMetadataHandlingService>();
        var fs = Substitute.For<IFileSystem>();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var processing = Substitute.For<IChapterProcessingService>();
        IngestProcessor processor = CreateProcessor(
            db,
            recognition,
            renaming,
            cbz,
            metadata,
            fs,
            chapterPartMerger,
            processing
        );

        string partOnePath = Path.Combine(_ingestRoot, "Series", "Chapter 1.1.cbz");
        string partTwoPath = Path.Combine(_ingestRoot, "Series", "Chapter 1.2.cbz");
        await File.WriteAllTextAsync(
            partOnePath,
            "ingest-part-one",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            partTwoPath,
            "ingest-part-two",
            TestContext.Current.CancellationToken
        );
        string mergedPath = Path.Combine(_notUpscaledRoot, "Series", "Chapter 1.cbz");
        await File.WriteAllTextAsync(
            mergedPath,
            "merged-output",
            TestContext.Current.CancellationToken
        );

        StubIngestDependencies(
            recognition,
            renaming,
            cbz,
            processing,
            library,
            manga,
            [PartChapter("Chapter 1.1.cbz", "1.1"), PartChapter("Chapter 1.2.cbz", "1.2")],
            chapterPartMerger
        );

        await Assert.ThrowsAsync<IOException>(() =>
            processor.ProcessAsync(library, TestContext.Current.CancellationToken)
        );

        Assert.Equal(
            "ingest-part-one",
            await File.ReadAllTextAsync(partOnePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "ingest-part-two",
            await File.ReadAllTextAsync(partTwoPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "merged-output",
            await File.ReadAllTextAsync(mergedPath, TestContext.Current.CancellationToken)
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        Assert.Equal(0, await verify.Chapters.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(
            0,
            await verify.MergedChapterInfos.CountAsync(TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IngestMerge_WhenInputPartSymlinksToProtectedLibraryOriginal_PreservesBoth()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        (Library library, Manga manga) = await SeedLibraryAsync(context);
        string libraryOriginalPath = Path.Combine(_notUpscaledRoot, "Series", "Other.cbz");
        await File.WriteAllTextAsync(
            libraryOriginalPath,
            "library-original",
            TestContext.Current.CancellationToken
        );
        context.Chapters.Add(
            new Chapter
            {
                FileName = "Other.cbz",
                RelativePath = Path.Combine("Series", "Other.cbz"),
                Manga = manga,
            }
        );
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        string partOnePath = Path.Combine(_ingestRoot, "Series", "Chapter 1.1.cbz");
        string partTwoPath = Path.Combine(_ingestRoot, "Series", "Chapter 1.2.cbz");
        try
        {
            File.CreateSymbolicLink(partOnePath, libraryOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        await File.WriteAllTextAsync(
            partTwoPath,
            "ingest-part-two",
            TestContext.Current.CancellationToken
        );
        string mergedPath = Path.Combine(_notUpscaledRoot, "Series", "Chapter 1.cbz");
        await File.WriteAllTextAsync(
            mergedPath,
            "merged-output",
            TestContext.Current.CancellationToken
        );

        var recognition = Substitute.For<IChapterInIngestRecognitionService>();
        var renaming = Substitute.For<ILibraryRenamingService>();
        var cbz = Substitute.For<ICbzConverter>();
        var metadata = Substitute.For<IMetadataHandlingService>();
        var fs = Substitute.For<IFileSystem>();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var processing = Substitute.For<IChapterProcessingService>();
        IngestProcessor processor = CreateProcessor(
            context,
            recognition,
            renaming,
            cbz,
            metadata,
            fs,
            chapterPartMerger,
            processing
        );

        StubIngestDependencies(
            recognition,
            renaming,
            cbz,
            processing,
            library,
            manga,
            [PartChapter("Chapter 1.1.cbz", "1.1"), PartChapter("Chapter 1.2.cbz", "1.2")],
            chapterPartMerger
        );

        await processor.ProcessAsync(library, TestContext.Current.CancellationToken);

        Assert.Equal(
            "library-original",
            await File.ReadAllTextAsync(libraryOriginalPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(partOnePath));
        Assert.False(File.Exists(partTwoPath));
    }

    private async Task<(Library Library, Manga Manga)> SeedLibraryAsync(
        ApplicationDbContext context
    )
    {
        var library = new Library
        {
            Name = "Merge Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = null,
            UpscaleOnIngest = false,
            MergeChapterParts = true,
            StripDetectionMode = StripDetectionMode.None,
            IngestPaths = [new LibraryIngestPath { Path = _ingestRoot, SortOrder = 0 }],
        };
        var manga = new Manga
        {
            PrimaryTitle = "Series",
            Library = library,
            MergeChapterParts = true,
        };
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (library, manga);
    }

    private static FoundChapter PartChapter(string fileName, string number) =>
        new(
            fileName,
            Path.Combine("Series", fileName),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", $"Chapter {number}", number)
        );

    private static void StubIngestDependencies(
        IChapterInIngestRecognitionService recognition,
        ILibraryRenamingService renaming,
        ICbzConverter cbz,
        IChapterProcessingService processing,
        Library library,
        Manga manga,
        List<FoundChapter> parts,
        IChapterPartMerger chapterPartMerger
    )
    {
        recognition
            .FindAllChaptersAt(
                library.IngestPaths[0].Path,
                library.FilterRules,
                Arg.Any<CancellationToken>()
            )
            .Returns(parts.ToAsyncEnumerable());
        renaming
            .ApplyRenameRules(Arg.Any<FoundChapter>(), library.RenameRules)
            .Returns(ci => (FoundChapter)ci[0]!);
        cbz.ConvertToCbz(Arg.Any<FoundChapter>(), Arg.Any<string>())
            .Returns(ci => (FoundChapter)ci[0]!);
        processing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
        processing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));

        var merged = new FoundChapter(
            "Chapter 1.cbz",
            Path.Combine("Series", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        chapterPartMerger
            .ProcessChapterMergingAsync(
                Arg.Any<List<FoundChapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<Func<FoundChapter, string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ChapterMergeResult(
                    [merged],
                    [
                        new MergeInfo(
                            merged,
                            parts
                                .Select(p => new OriginalChapterPart { FileName = p.FileName })
                                .ToList(),
                            "1"
                        ),
                    ]
                )
            );
    }

    private static IngestProcessor CreateProcessor(
        ApplicationDbContext db,
        IChapterInIngestRecognitionService recognition,
        ILibraryRenamingService renaming,
        ICbzConverter cbz,
        IMetadataHandlingService metadata,
        IFileSystem fs,
        IChapterPartMerger chapterPartMerger,
        IChapterProcessingService processing
    )
    {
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

        return new IngestProcessor(
            db,
            recognition,
            renaming,
            cbz,
            Substitute.For<ILogger<IngestProcessor>>(),
            taskQueue,
            metadata,
            fs,
            Substitute.For<IChapterChangedNotifier>(),
            chapterPartMerger,
            Substitute.For<IChapterMergeCoordinator>(),
            processor,
            distributedProcessor,
            Substitute.For<IImageFilterService>(),
            processing,
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<IngestProcessor>>()
        );
    }

    private sealed class ThrowingSaveContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new IOException("simulated save failure");
    }
}
