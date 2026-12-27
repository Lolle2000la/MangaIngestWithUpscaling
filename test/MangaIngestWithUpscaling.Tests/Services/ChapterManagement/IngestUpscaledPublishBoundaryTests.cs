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
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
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
    public async Task ProcessAsync_WhenUpscaledIngestMarksExistingChapterRow_SyncsMarkerIntoPerPageRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "sync-updated"
        );

        // The chapter row already exists: the guarded mark update commits immediately, so the
        // marker sync must run right after the mark, against the published target path.
        db.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
                Manga = manga,
            }
        );
        await db.SaveChangesAsync(ct);
        int chapterId = (await db.Chapters.SingleAsync(c => c.FileName == "Chapter 1.cbz", ct)).Id;

        IChapterUpscaleSyncService sync = RecordingUpscaleSyncService();
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem(), sync);
        FoundChapter chapter = CreateChapter();

        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.True((await db.Chapters.SingleAsync(c => c.Id == chapterId, ct)).IsUpscaled);
        Assert.True(File.Exists(targetPath));
        await sync.Received(1)
            .SyncChapterAsync(chapterId, targetPath, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledIngestMarksExistingChapterRow_SchedulesLegacyColorRepair()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "sched-existing"
        );

        db.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
                Manga = manga,
            }
        );
        await db.SaveChangesAsync(ct);
        int chapterId = (await db.Chapters.SingleAsync(c => c.FileName == "Chapter 1.cbz", ct)).Id;

        IChapterUpscaleSyncService sync = RecordingUpscaleSyncService();
        ILegacyColorRepairScheduler scheduler = Substitute.For<ILegacyColorRepairScheduler>();
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem(), sync, scheduler);
        FoundChapter chapter = CreateChapter();

        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        // The chapter row was adopted as upscaled and its marker sync concluded: the chapter is
        // handed to the legacy colour-repair scheduler, which applies its own eligibility rules.
        Assert.True((await db.Chapters.SingleAsync(c => c.Id == chapterId, ct)).IsUpscaled);
        await scheduler.Received(1).TryScheduleAsync(chapterId, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenLegacyColorRepairSchedulerThrows_StillPublishesAndMarks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "sched-throws"
        );

        db.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
                Manga = manga,
            }
        );
        await db.SaveChangesAsync(ct);
        int chapterId = (await db.Chapters.SingleAsync(c => c.FileName == "Chapter 1.cbz", ct)).Id;

        // A scheduling failure must never fail the ingest: the archive is published and the row
        // is marked regardless.
        ILegacyColorRepairScheduler scheduler = Substitute.For<ILegacyColorRepairScheduler>();
        scheduler
            .TryScheduleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ =>
                Task.FromException<bool>(new InvalidOperationException("scheduler exploded"))
            );
        IngestSetup setup = BuildIngestProcessor(
            db,
            new GenericFileSystem(),
            RecordingUpscaleSyncService(),
            scheduler
        );
        FoundChapter chapter = CreateChapter();

        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.True((await db.Chapters.SingleAsync(c => c.Id == chapterId, ct)).IsUpscaled);
        Assert.True(File.Exists(targetPath));
        await scheduler.Received(1).TryScheduleAsync(chapterId, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledIngestAddsChapterRow_SyncsMarkerAfterTheWorkUnitSave()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "sync-added"
        );

        // No row exists yet: the ingest adds it in-memory and the work-unit save persists it, so
        // the marker sync must wait for that save and then run against the real chapter id.
        IChapterUpscaleSyncService sync = RecordingUpscaleSyncService();
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem(), sync);
        FoundChapter chapter = CreateChapter();

        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.True(stored.IsUpscaled);
        Assert.True(File.Exists(targetPath));
        await sync.Received(1)
            .SyncChapterAsync(stored.Id, targetPath, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaleRowSyncFails_StillPublishesAndMarksTheChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "sync-failure"
        );

        db.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
                Manga = manga,
            }
        );
        await db.SaveChangesAsync(ct);
        int chapterId = (await db.Chapters.SingleAsync(c => c.FileName == "Chapter 1.cbz", ct)).Id;

        // A failing row sync must never abort the ingest: the archive is published, the row is
        // marked and the failure is left for the integrity backfill to recover.
        IChapterUpscaleSyncService sync = Substitute.For<IChapterUpscaleSyncService>();
        sync.SyncChapterAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException<ChapterUpscaleSyncResult>(
                    new InvalidOperationException("db down")
                )
            );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem(), sync);
        FoundChapter chapter = CreateChapter();

        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.True((await db.Chapters.SingleAsync(c => c.Id == chapterId, ct)).IsUpscaled);
        Assert.True(File.Exists(targetPath));
    }

    private static IChapterUpscaleSyncService RecordingUpscaleSyncService()
    {
        IChapterUpscaleSyncService sync = Substitute.For<IChapterUpscaleSyncService>();
        sync.SyncChapterAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ChapterUpscaleSyncResult(ChapterUpscaleSyncOutcome.Synced, 1));
        return sync;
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenSourceIsReDeliveredWhilePublishGateHeld_PublishesOldSourceAndPreservesNewSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "redeliver-success"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] originalUpscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDirectory);
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [targetPath],
            ct
        );
        Task ingestTask = Task.Run(() => setup.Processor.ProcessAsync(library, ct), ct);
        await WaitForBoundaryGateWaitAsync(targetDirectory, targetPath, ingestTask, ct);

        Assert.False(File.Exists(upscaledPath));
        CreateArchive(upscaledPath, 9);
        byte[] reDeliveredBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

        held.Dispose();
        await ingestTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(reDeliveredBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        Assert.DoesNotContain(Directory.GetFiles(targetDirectory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || path.Contains(".miwu-delete-", StringComparison.Ordinal)
        );
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.True(stored.IsUpscaled);
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("re-delivered source", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenTargetAppearsWhilePublishGateHeld_PreservesExistingTargetAndRestoresSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "target-race"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] originalUpscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDirectory);
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [targetPath],
            ct
        );
        Task ingestTask = Task.Run(() => setup.Processor.ProcessAsync(library, ct), ct);
        await WaitForBoundaryGateWaitAsync(targetDirectory, targetPath, ingestTask, ct);

        byte[] existingTargetBytes = "existing-target-during-gate"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, existingTargetBytes, ct);

        held.Dispose();
        await ingestTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(existingTargetBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        Assert.Empty(Directory.GetFiles(targetDirectory, ".miwu-staged-*"));
        Assert.DoesNotContain(Directory.GetFiles(targetDirectory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("Preserved existing destination", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenTargetAppearsAndSourceIsReDeliveredWhilePublishGateHeld_PreservesAllArchives()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "target-and-redeliver-race"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] originalUpscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDirectory);
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [targetPath],
            ct
        );
        Task ingestTask = Task.Run(() => setup.Processor.ProcessAsync(library, ct), ct);
        await WaitForBoundaryGateWaitAsync(targetDirectory, targetPath, ingestTask, ct);

        Assert.False(File.Exists(upscaledPath));
        CreateArchive(upscaledPath, 9);
        byte[] reDeliveredBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        byte[] existingTargetBytes = "existing-target-during-refusal-gate"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, existingTargetBytes, ct);

        held.Dispose();
        await ingestTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(existingTargetBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(reDeliveredBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        string durableStaged = Assert.Single(Directory.GetFiles(targetDirectory, ".miwu-staged-*"));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(durableStaged, ct));
        Assert.DoesNotContain(Directory.GetFiles(targetDirectory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "re-delivered ingest upscaled source",
                StringComparison.Ordinal
            )
            && entry.Message.Contains(".miwu-staged-", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenStagingMoveLeavesByteIdenticalDuplicate_DeletesVerifiedDuplicateOnSuccess()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "non-consuming-success"
        );
        var fileSystem = new NonConsumingStagingMoveFileSystem(
            new GenericFileSystem(),
            ".ingestupscale"
        );
        IngestSetup setup = BuildIngestProcessor(db, fileSystem);
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] originalUpscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.False(File.Exists(upscaledPath));
        AssertNoTempOrQuarantineFiles(targetDirectory);
        AssertNoTempOrQuarantineFiles(upscaledRoot);
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenDuplicateSourceIsReplacedBeforeQuarantineMove_PreservesNewSourceAndTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "non-consuming-replaced-before-quarantine"
        );
        var replacementBytes = BuildArchiveBytes(9);
        var fileSystem = new ControllableDuplicateMoveFileSystem(
            new GenericFileSystem(),
            beforeQuarantineMove: sourcePath =>
            {
                File.Delete(sourcePath);
                File.WriteAllBytes(sourcePath, replacementBytes);
            }
        );
        IngestSetup setup = BuildIngestProcessor(db, fileSystem);
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] originalUpscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(replacementBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        AssertNoTempOrQuarantineFiles(upscaledRoot);
        AssertNoTempOrQuarantineFiles(targetDirectory);
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.True(stored.IsUpscaled);
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "duplicate cleanup of ingest source",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("not completed", StringComparison.Ordinal)
            && entry.Message.Contains("preserved", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenDuplicateSourceIsReDeliveredAfterQuarantineMove_PreservesNewSourceTargetAndDeletesQuarantine()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "non-consuming-redelivered-after-quarantine"
        );
        var replacementBytes = BuildArchiveBytes(9);
        var fileSystem = new ControllableDuplicateMoveFileSystem(
            new GenericFileSystem(),
            afterQuarantineMove: sourcePath => File.WriteAllBytes(sourcePath, replacementBytes)
        );
        IngestSetup setup = BuildIngestProcessor(db, fileSystem);
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] originalUpscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(replacementBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        AssertNoTempOrQuarantineFiles(upscaledRoot);
        AssertNoTempOrQuarantineFiles(targetDirectory);
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenDuplicateSourceIsReplacedWhilePublishGateHeld_PreservesReplacementSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "non-consuming-replaced"
        );
        var fileSystem = new NonConsumingStagingMoveFileSystem(
            new GenericFileSystem(),
            ".ingestupscale"
        );
        IngestSetup setup = BuildIngestProcessor(db, fileSystem);
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] originalUpscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDirectory);
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [targetPath],
            ct
        );
        Task ingestTask = Task.Run(() => setup.Processor.ProcessAsync(library, ct), ct);
        await WaitForBoundaryGateWaitAsync(targetDirectory, targetPath, ingestTask, ct);

        Assert.True(File.Exists(upscaledPath));
        File.Delete(upscaledPath);
        CreateArchive(upscaledPath, 9);
        byte[] replacementBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

        held.Dispose();
        await ingestTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(replacementBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        Assert.DoesNotContain(Directory.GetFiles(targetDirectory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.True(stored.IsUpscaled);
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "no longer matches the verified duplicate",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenTargetAppearsWhileGateHeldWithDuplicateSource_PreservesSourceTargetAndDurableStaged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "non-consuming-target-race"
        );
        var fileSystem = new NonConsumingStagingMoveFileSystem(
            new GenericFileSystem(),
            ".ingestupscale"
        );
        IngestSetup setup = BuildIngestProcessor(db, fileSystem);
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] originalUpscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDirectory);
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [targetPath],
            ct
        );
        Task ingestTask = Task.Run(() => setup.Processor.ProcessAsync(library, ct), ct);
        await WaitForBoundaryGateWaitAsync(targetDirectory, targetPath, ingestTask, ct);

        byte[] existingTargetBytes = "existing-target-with-duplicate-source"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, existingTargetBytes, ct);

        held.Dispose();
        await ingestTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(existingTargetBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        string durableStaged = Assert.Single(Directory.GetFiles(targetDirectory, ".miwu-staged-*"));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(durableStaged, ct));
        Assert.DoesNotContain(Directory.GetFiles(targetDirectory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenPublishMoveFailsAndSourceIsReDelivered_PreservesNewSourceAndDurablyStagesTransientOldArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "move-fail-redelivered"
        );
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] originalUpscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDirectory);
        var failingFileSystem = new FailDestinationMoveFileSystem(
            new GenericFileSystem(),
            targetPath
        );
        IngestSetup setup = BuildIngestProcessor(db, failingFileSystem);
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [targetPath],
            ct
        );
        Task ingestTask = Task.Run(() => setup.Processor.ProcessAsync(library, ct), ct);
        await WaitForBoundaryGateWaitAsync(targetDirectory, targetPath, ingestTask, ct);

        Assert.False(File.Exists(upscaledPath));
        CreateArchive(upscaledPath, 9);
        byte[] reDeliveredBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

        held.Dispose();
        await ingestTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.False(File.Exists(targetPath));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(reDeliveredBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        string durableStaged = Assert.Single(Directory.GetFiles(targetDirectory, ".miwu-staged-*"));
        Assert.Equal(originalUpscaledBytes, await File.ReadAllBytesAsync(durableStaged, ct));
        Assert.DoesNotContain(Directory.GetFiles(targetDirectory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "durably staged the previous ingest archive",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenTargetIsDanglingSymlink_PreservesLinkAndSourceAndDoesNotMarkUpscaled()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "dangling-target-symlink"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] sourceBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDirectory);
        string missingTarget = Path.Combine(targetDirectory, "missing.cbz");
        try
        {
            File.CreateSymbolicLink(targetPath, missingTarget);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.Equal(missingTarget, new FileInfo(targetPath).LinkTarget);
        Assert.DoesNotContain(Directory.GetFileSystemEntries(targetDirectory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenTargetIsLoopingSymlink_PreservesLinkAndSourceAndDoesNotMarkUpscaled()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "looping-target-symlink"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] sourceBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDirectory);
        string loopPeer = Path.Combine(targetDirectory, "loop-peer.cbz");
        try
        {
            File.CreateSymbolicLink(targetPath, loopPeer);
            File.CreateSymbolicLink(loopPeer, targetPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.Equal(loopPeer, new FileInfo(targetPath).LinkTarget);
        Assert.Equal(targetPath, new FileInfo(loopPeer).LinkTarget);
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenTargetIsDirectory_PreservesDirectoryAndSourceAndDoesNotMarkUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ApplicationDbContext db = _testDb.Context;
        (Library library, Manga manga, string originalRoot, string upscaledRoot) = await SeedAsync(
            db,
            "directory-target"
        );
        IngestSetup setup = BuildIngestProcessor(db, new GenericFileSystem());
        FoundChapter chapter = CreateChapter();
        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        string upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
        CreateArchive(originalPath, 1);
        CreateArchive(upscaledPath, 2);
        byte[] sourceBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, "Series", "Chapter 1.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetPath);
        StubDependencies(setup, library, manga, originalRoot, upscaledRoot, upscaledPath, chapter);

        await setup.Processor.ProcessAsync(library, ct);

        Assert.True(Directory.Exists(targetPath));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        Assert.Empty(Directory.GetFiles(targetDirectory));
        Chapter stored = Assert.Single(
            await db.Chapters.Where(c => c.FileName == "Chapter 1.cbz").ToListAsync(ct)
        );
        Assert.False(stored.IsUpscaled);
    }

    private static async Task WaitForBoundaryGateWaitAsync(
        string targetDirectory,
        string targetPath,
        Task ingestTask,
        CancellationToken ct
    )
    {
        long deadline = Environment.TickCount64 + 10_000;
        while (
            Environment.TickCount64 < deadline
            && !ingestTask.IsCompleted
            && (
                !Directory
                    .GetFiles(targetDirectory)
                    .Any(path => path.EndsWith(".tmp", StringComparison.Ordinal))
                || ChapterArchiveWriteGate.ReferencesFor(targetPath) < 2
            )
        )
        {
            await Task.Delay(20, ct);
        }

        Assert.False(ingestTask.IsCompleted);
        Assert.Contains(Directory.GetFiles(targetDirectory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Assert.True(ChapterArchiveWriteGate.ReferencesFor(targetPath) >= 2);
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

    private static IngestSetup BuildIngestProcessor(
        ApplicationDbContext db,
        IFileSystem fileSystem,
        IChapterUpscaleSyncService? upscaleSyncService = null,
        ILegacyColorRepairScheduler? legacyColorRepairScheduler = null
    )
    {
        var chapterRecognition = Substitute.For<IChapterInIngestRecognitionService>();
        var renaming = Substitute.For<ILibraryRenamingService>();
        var cbz = Substitute.For<ICbzConverter>();
        var logger = new CapturingLogger<IngestProcessor>();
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
            Substitute.For<IStringLocalizer<IngestProcessor>>(),
            upscaleSyncService,
            legacyColorRepairScheduler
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

    private static void CreateArchive(string path, byte marker)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        using Stream page = archive.CreateEntry("001.jpg").Open();
        page.Write([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, marker]);
    }

    private static byte[] BuildArchiveBytes(byte marker)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream page = archive.CreateEntry("001.jpg").Open();
            page.Write([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, marker]);
        }

        return stream.ToArray();
    }

    private static void AssertNoTempOrQuarantineFiles(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        Assert.DoesNotContain(Directory.GetFiles(root, "*", SearchOption.AllDirectories), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || path.Contains(".miwu-delete-", StringComparison.Ordinal)
        );
    }

    private sealed record IngestSetup(
        IngestProcessor Processor,
        IChapterInIngestRecognitionService ChapterRecognition,
        ILibraryRenamingService Renaming,
        ICbzConverter Cbz,
        IChapterProcessingService ChapterProcessing,
        CapturingLogger<IngestProcessor> Logger
    );

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _sync = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            lock (_sync)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private sealed class NonConsumingStagingMoveFileSystem(
        IFileSystem inner,
        string stagingLabelFragment
    ) : IFileSystem
    {
        public void Move(string sourceFileName, string destFileName)
        {
            if (IsStagingDestination(destFileName))
            {
                File.Copy(sourceFileName, destFileName, overwrite: false);
                return;
            }

            inner.Move(sourceFileName, destFileName);
        }

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            if (IsStagingDestination(destFileName))
            {
                File.Copy(sourceFileName, destFileName, overwrite);
                return;
            }

            inner.Move(sourceFileName, destFileName, overwrite);
        }

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => inner.ApplyPermissions(path);

        public bool FileExists(string path) => inner.FileExists(path);

        private bool IsStagingDestination(string path) =>
            Path.GetFileName(path).Contains(stagingLabelFragment, StringComparison.Ordinal);
    }

    private sealed class ControllableDuplicateMoveFileSystem : IFileSystem
    {
        private const string StagingLabelFragment = ".ingestupscale";
        private readonly IFileSystem _inner;
        private readonly Action<string>? _beforeQuarantineMove;
        private readonly Action<string>? _afterQuarantineMove;

        public ControllableDuplicateMoveFileSystem(
            IFileSystem inner,
            Action<string>? beforeQuarantineMove = null,
            Action<string>? afterQuarantineMove = null
        )
        {
            _inner = inner;
            _beforeQuarantineMove = beforeQuarantineMove;
            _afterQuarantineMove = afterQuarantineMove;
        }

        public void Move(string sourceFileName, string destFileName) =>
            MoveCore(sourceFileName, destFileName, overwrite: false, twoArgumentMove: true);

        public void Move(string sourceFileName, string destFileName, bool overwrite) =>
            MoveCore(sourceFileName, destFileName, overwrite, twoArgumentMove: false);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);

        private void MoveCore(
            string sourceFileName,
            string destFileName,
            bool overwrite,
            bool twoArgumentMove
        )
        {
            string destinationName = Path.GetFileName(destFileName);
            if (destinationName.Contains(StagingLabelFragment, StringComparison.Ordinal))
            {
                // Non-consuming staging move: leaves the ingest source duplicate in place.
                File.Copy(sourceFileName, destFileName, overwrite);
                return;
            }

            if (
                destinationName.StartsWith(
                    TempSiblingPath.DeleteQuarantinePrefix,
                    StringComparison.Ordinal
                )
            )
            {
                _beforeQuarantineMove?.Invoke(sourceFileName);
                if (twoArgumentMove)
                {
                    _inner.Move(sourceFileName, destFileName);
                }
                else
                {
                    _inner.Move(sourceFileName, destFileName, overwrite);
                }

                _afterQuarantineMove?.Invoke(sourceFileName);
                return;
            }

            if (twoArgumentMove)
            {
                _inner.Move(sourceFileName, destFileName);
            }
            else
            {
                _inner.Move(sourceFileName, destFileName, overwrite);
            }
        }
    }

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
