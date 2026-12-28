using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TestContext = Xunit.TestContext;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity;

/// <summary>
/// Regression tests for the durable per-page row maintenance that follows library integrity
/// transitions: a chapter unmarked as upscaled (or losing its upscaled archive) must have its
/// rows cleared, and a chapter newly established as upscaled must have its marker synced into
/// rows. The sync/clear services are substituted: these tests pin the call sites and arguments,
/// while the real persistence behaviour is covered by the metadata/sync service tests.
/// </summary>
public class LibraryIntegrityCheckerUpscaleMetadataTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _db;
    private readonly IDbContextFactory<ApplicationDbContext> _factory;
    private readonly IMetadataHandlingService _metadata;
    private readonly IChapterInIngestRecognitionService _chapterRecognition;
    private readonly IUpscalerJsonHandlingService _upscalerJsonHandling;
    private readonly IFileSystem _fileSystem;
    private readonly IOptions<IntegrityCheckerConfig> _options;
    private readonly ITaskQueue _taskQueue;
    private readonly ICbzConverter _cbzConverter;
    private readonly ISplitProcessingCoordinator _splitCoordinator;

    public LibraryIntegrityCheckerUpscaleMetadataTests()
    {
        _db = TestDatabaseHelper.CreateDatabase();
        _factory = _db.CreateFactory();
        _metadata = Substitute.For<IMetadataHandlingService>();
        _chapterRecognition = Substitute.For<IChapterInIngestRecognitionService>();
        _upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        _fileSystem = Substitute.For<IFileSystem>();
        _taskQueue = Substitute.For<ITaskQueue>();
        _cbzConverter = Substitute.For<ICbzConverter>();
        _splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        _cbzConverter.FixImageExtensionsInCbz(Arg.Any<string>()).Returns(false);
        _options = Options.Create(new IntegrityCheckerConfig { MaxParallelism = 1 });
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_WhenUpscaledArchiveMissing_ClearsPerPageRowsAfterUnmarking()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);

        string rel = "Series/Ch1.cbz";
        Directory.CreateDirectory(Path.Combine(lib.NotUpscaledLibraryPath, "Series"));
        // Only the original exists: the upscaled archive is intentionally missing.
        File.WriteAllText(Path.Combine(lib.NotUpscaledLibraryPath, rel), "orig");

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);

        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch1", null));

        IChapterUpscaleMetadataService upscaleMetadata =
            Substitute.For<IChapterUpscaleMetadataService>();
        IChapterUpscaleSyncService sync = RecordingSyncService();
        LibraryIntegrityChecker checker = CreateChecker(ctx, sync, upscaleMetadata);

        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        await using (ApplicationDbContext verifyCtx = _db.CreateContext())
        {
            Chapter reloaded = await verifyCtx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.False(reloaded.IsUpscaled);
        }
        // The chapter is genuinely not upscaled anymore: its per-page rows must be cleared and
        // no marker sync may run against the now-missing archive.
        await upscaleMetadata
            .Received(1)
            .ClearChapterPageMetadataAsync(chapter.Id, Arg.Any<CancellationToken>());
        await sync.DidNotReceive()
            .SyncChapterAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_WhenValidUpscaleFound_MarksChapterUpscaledAndSyncsPerPageRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);

        string rel = "Series/Ch1.cbz";
        Directory.CreateDirectory(Path.Combine(lib.NotUpscaledLibraryPath, "Series"));
        Directory.CreateDirectory(Path.Combine(lib.UpscaledLibraryPath!, "Series"));
        File.WriteAllText(Path.Combine(lib.NotUpscaledLibraryPath, rel), "orig");
        File.WriteAllText(Path.Combine(lib.UpscaledLibraryPath!, rel), "up");

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);

        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(true));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch1", null));

        IChapterUpscaleMetadataService upscaleMetadata =
            Substitute.For<IChapterUpscaleMetadataService>();
        IChapterUpscaleSyncService sync = RecordingSyncService();
        LibraryIntegrityChecker checker = CreateChecker(ctx, sync, upscaleMetadata);

        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        await using (ApplicationDbContext verifyCtx = _db.CreateContext())
        {
            Chapter reloaded = await verifyCtx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.True(reloaded.IsUpscaled);
        }
        // The chapter was established as upscaled: its marker must be synced into per-page rows
        // against the published upscaled path, and no clear may run.
        await sync.Received(1)
            .SyncChapterAsync(
                chapter.Id,
                Path.Combine(lib.UpscaledLibraryPath!, rel),
                Arg.Any<CancellationToken>()
            );
        await upscaleMetadata
            .DidNotReceive()
            .ClearChapterPageMetadataAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private LibraryIntegrityChecker CreateChecker(
        ApplicationDbContext ctx,
        IChapterUpscaleSyncService sync,
        IChapterUpscaleMetadataService upscaleMetadata
    ) =>
        new(
            ctx,
            _factory,
            _metadata,
            _chapterRecognition,
            new ChapterProcessingService(
                ctx,
                _upscalerJsonHandling,
                _fileSystem,
                Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
                NullLogger<ChapterProcessingService>.Instance
            ),
            _taskQueue,
            _cbzConverter,
            NullLogger<LibraryIntegrityChecker>.Instance,
            _options,
            _splitCoordinator,
            new SplitProcessingStateManager(
                _factory,
                NullLogger<SplitProcessingStateManager>.Instance
            ),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>(),
            TestSchedulerFactory.CreateSubstitute(),
            null,
            null,
            sync,
            upscaleMetadata
        );

    private static IChapterUpscaleSyncService RecordingSyncService()
    {
        IChapterUpscaleSyncService sync = Substitute.For<IChapterUpscaleSyncService>();
        sync.SyncChapterAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ChapterUpscaleSyncResult(ChapterUpscaleSyncOutcome.Synced, 1));
        return sync;
    }
}
