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
using MangaIngestWithUpscaling.Shared.Helpers;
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

public class IngestUpscaledPublishBoundaryTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly string _tempRoot;

    public IngestUpscaledPublishBoundaryTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _tempRoot = Directory.CreateTempSubdirectory("ingest-upscaled-boundary-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledIngestMatches_PublishesThroughBoundaryAndMarksChapterUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "success"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();

        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.False(File.Exists(upscaledPath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(targetPath, ct));

        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.True(stored.IsUpscaled);
        Assert.True(
            File.Exists(Path.Combine(library.NotUpscaledLibraryPath, "Series", "Chapter 1.cbz"))
        );
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(targetPath)!), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledTargetAlreadyExists_PreservesTargetAndSourceAndDoesNotMarkUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "conflict"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();

        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        byte[] targetBytes = "existing-upscaled-target"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, targetBytes, ct);
        byte[] sourceBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(upscaledPath, ct));

        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledTargetSymlinksAnotherChapterOriginal_PreservesAllAndDoesNotMarkUpscaled()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "symlink"
        );
        string otherOriginalPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            "Series",
            "Other.cbz"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(otherOriginalPath)!);
        byte[] otherBytes = "other-chapter-original"u8.ToArray();
        await File.WriteAllBytesAsync(otherOriginalPath, otherBytes, ct);
        db.Chapters.Add(
            new Chapter
            {
                FileName = "Other.cbz",
                RelativePath = Path.Combine("Series", "Other.cbz"),
                Manga = manga,
            }
        );
        await db.SaveChangesAsync(ct);

        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] sourceBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        try
        {
            File.CreateSymbolicLink(targetPath, otherOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.Equal(otherBytes, await File.ReadAllBytesAsync(otherOriginalPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        Assert.Equal(otherOriginalPath, new FileInfo(targetPath).LinkTarget);
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenPublishMoveFails_RestoresIngestSourceAndMarksNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "move-fail"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] sourceBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");

        // Swap in a file system that fails the publish move onto the final target only.
        var failingFileSystem = new FailDestinationMoveFileSystem(
            new GenericFileSystem(),
            targetPath
        );
        setup = BuildIngestProcessor(db, failingFileSystem);
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.False(File.Exists(targetPath));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(targetPath)!), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhileTargetGateIsHeld_PublishWaitsWithoutPartialTargetAndThenSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "gate"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDirectory);
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [targetPath],
            ct
        );
        Task ingestTask = Task.Run(() => setup.Processor.ProcessAsync(library, ct), ct);

        long deadline = Environment.TickCount64 + 10_000;
        while (
            Environment.TickCount64 < deadline
            && !ingestTask.IsCompleted
            && !Directory
                .GetFiles(targetDirectory)
                .Any(path => path.EndsWith(".tmp", StringComparison.Ordinal))
        )
        {
            await Task.Delay(20, ct);
        }

        Assert.False(ingestTask.IsCompleted);
        Assert.False(File.Exists(targetPath));
        Assert.Contains(Directory.GetFiles(targetDirectory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );

        held.Dispose();
        await ingestTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(upscaledPath));
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.True(stored.IsUpscaled);
    }

    private async Task<(
        Library Library,
        Manga Manga,
        string OriginalRoot,
        string UpscaledRoot
    )> SeedAsync(ApplicationDbContext db, string name)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Path.Combine(_tempRoot, name, "original-ingest");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled-ingest");
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledLibraryRoot = Path.Combine(_tempRoot, name, "upscaled");
        Directory.CreateDirectory(originalRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledLibraryRoot);

        var library = new Library
        {
            Name = "Boundary Library",
            IngestPaths =
            [
                new LibraryIngestPath { Path = originalRoot, SortOrder = 0 },
                new LibraryIngestPath { Path = upscaledRoot, SortOrder = 1 },
            ],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledLibraryRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);
        return (library, manga, originalRoot, upscaledRoot);
    }

    private static FoundChapter CreateChapter() =>
        new(
            "Chapter 1.cbz",
            Path.Combine("Series", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );

    private static void StubDependencies(
        IngestSetup setup,
        Library library,
        Manga manga,
        string originalRoot,
        string upscaledRoot,
        string upscaledFullPath,
        FoundChapter chapter
    )
    {
        setup
            .ChapterRecognition.FindAllChaptersAt(
                originalRoot,
                library.FilterRules,
                Arg.Any<CancellationToken>()
            )
            .Returns(new List<FoundChapter> { chapter }.ToAsyncEnumerable());
        setup
            .ChapterRecognition.FindAllChaptersAt(
                upscaledRoot,
                library.FilterRules,
                Arg.Any<CancellationToken>()
            )
            .Returns(new List<FoundChapter> { chapter }.ToAsyncEnumerable());
        setup
            .ChapterProcessing.DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                Task.FromResult(
                    (
                        string.Equals(
                            ci.ArgAt<string>(0),
                            upscaledFullPath,
                            StringComparison.Ordinal
                        ),
                        (UpscalerProfileJsonDto?)null
                    )
                )
            );
        setup
            .ChapterProcessing.GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));
        setup
            .Renaming.ApplyRenameRules(Arg.Any<FoundChapter>(), library.RenameRules)
            .Returns(ci => (FoundChapter)ci[0]!);
        setup
            .Cbz.ConvertToCbz(Arg.Any<FoundChapter>(), Arg.Any<string>())
            .Returns(ci => (FoundChapter)ci[0]!);
        setup.Cbz.FixImageExtensionsInCbz(Arg.Any<string>()).Returns(false);
    }

    private static IngestSetup BuildIngestProcessor(ApplicationDbContext db, IFileSystem fileSystem)
    {
        var chapterRecognition = Substitute.For<IChapterInIngestRecognitionService>();
        var renaming = Substitute.For<ILibraryRenamingService>();
        var cbz = Substitute.For<ICbzConverter>();
        var logger = Substitute.For<ILogger<IngestProcessor>>();
        var metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            fileSystem
        );
        var changedNotifier = Substitute.For<IChapterChangedNotifier>();
        changedNotifier.Notify(Arg.Any<Chapter>(), Arg.Any<bool>()).Returns(Task.CompletedTask);
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var mergeCoordinator = Substitute.For<IChapterMergeCoordinator>();
        mergeCoordinator
            .IsChapterPartAlreadyMergedAsync(
                Arg.Any<string>(),
                Arg.Any<Manga>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(false));
        mergeCoordinator
            .ProcessExistingChapterPartsForMergingAsync(
                Arg.Any<Manga>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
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
            fileSystem,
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

        return new IngestSetup(ingest, chapterRecognition, renaming, cbz, chapterProcessingService);
    }

    private static void CreateArchive(string path, byte marker)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        using Stream page = archive.CreateEntry("001.jpg").Open();
        page.Write([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, marker]);
    }

    private sealed record IngestSetup(
        IngestProcessor Processor,
        IChapterInIngestRecognitionService ChapterRecognition,
        ILibraryRenamingService Renaming,
        ICbzConverter Cbz,
        IChapterProcessingService ChapterProcessing
    );

    private sealed class FailDestinationMoveFileSystem(IFileSystem inner, string failingDestination)
        : IFileSystem
    {
        public void Move(string sourceFileName, string destFileName) =>
            inner.Move(sourceFileName, destFileName);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            if (PathEquals(destFileName, failingDestination))
            {
                throw new IOException($"Injected publish move failure for '{destFileName}'.");
            }

            inner.Move(sourceFileName, destFileName, overwrite);
        }

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => inner.ApplyPermissions(path);

        public bool FileExists(string path) => inner.FileExists(path);

        private static bool PathEquals(string first, string second) =>
            string.Equals(
                Path.GetFullPath(first),
                Path.GetFullPath(second),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            );
    }
}
