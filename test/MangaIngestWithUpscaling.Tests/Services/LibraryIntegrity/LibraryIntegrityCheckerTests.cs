using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data.Common;
using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TestContext = Xunit.TestContext;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity;

public class LibraryIntegrityCheckerTests : IAsyncDisposable
{
    private readonly SharedSqliteDb _db;
    private readonly IDbContextFactory<ApplicationDbContext> _factory;
    private readonly IMetadataHandlingService _metadata;
    private readonly IChapterInIngestRecognitionService _chapterRecognition;
    private readonly IUpscalerJsonHandlingService _upscalerJsonHandling;
    private readonly IFileSystem _fileSystem;
    private readonly IOptions<IntegrityCheckerConfig> _options;
    private readonly ITaskQueue _taskQueue;
    private readonly ICbzConverter _cbzConverter;
    private readonly ISplitProcessingCoordinator _splitCoordinator;

    public LibraryIntegrityCheckerTests()
    {
        _db = new SharedSqliteDb();
        _factory = new TestDbContextFactory(_db);
        _metadata = Substitute.For<IMetadataHandlingService>();
        _chapterRecognition = Substitute.For<IChapterInIngestRecognitionService>();
        _upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        _fileSystem = Substitute.For<IFileSystem>();
        _taskQueue = Substitute.For<ITaskQueue>();
        _cbzConverter = Substitute.For<ICbzConverter>();
        _splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        // Mock FixImageExtensionsInCbz to return false (no changes) by default
        _cbzConverter.FixImageExtensionsInCbz(Arg.Any<string>()).Returns(false);
        _options = Options.Create(new IntegrityCheckerConfig { MaxParallelism = 1 });
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UpscaledValid_AlreadyMarked_OnlyFixesMetadata()
    {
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
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);

        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(true));
        // Provide valid metadata and allow WriteComicInfo to be called (no-op)
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ =>
            {
                /* no-op */
            });

        // Sanity: ensure upscaled file exists before running (valid upscale present)
        string upscaledPath = Path.Combine(lib.UpscaledLibraryPath!, rel);
        Assert.True(File.Exists(upscaledPath), "Test setup error: upscaled file missing");
        Assert.Equal(upscaledPath, chapter.UpscaledFullPath);

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        // Since IsUpscaled was already true and pages equal, we don't mark corrected; metadata could be fixed
        Assert.False(changed);
        Chapter reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
        Assert.True(reloaded.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ParallelPass_ForwardsThePerWorkerContextToSplitDetection()
    {
        // Regression guard: the parallel pass runs each chapter against its own DbContext, but the
        // split-detection enqueue used to reach for the shared scoped context instead. Forwarding
        // the worker context is what keeps the parallel pass off the circuit-scoped instance.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            StripDetectionMode = StripDetectionMode.DetectOnly,
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);

        string rel = "Series/Ch1.cbz";
        Directory.CreateDirectory(Path.Combine(lib.NotUpscaledLibraryPath, "Series"));
        File.WriteAllText(Path.Combine(lib.NotUpscaledLibraryPath, rel), "orig");

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "ch1.cbz",
            RelativePath = rel,
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
        _splitCoordinator
            .ShouldProcessAsync(
                Arg.Any<int>(),
                Arg.Any<StripDetectionMode>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        await checker.CheckIntegrity(manga, ct);

        await _splitCoordinator
            .Received(1)
            .EnqueueDetectionAsync(
                chapter.Id,
                Arg.Is<ApplicationDbContext>(c => c != null && !ReferenceEquals(c, ctx)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ExistingUpscaleTask_ReturnsMaybeInProgress_NoTouch()
    {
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
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Seed an existing UpscaleTask for this chapter
        var dummyProfile = new UpscalerProfile
        {
            Name = "P",
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var existingUpscale = new PersistedTask
        {
            Data = new UpscaleTask(chapter, dummyProfile),
            Order = 1,
        };
        ctx.PersistedTasks.Add(existingUpscale);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool result = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        Assert.True(result); // MaybeInProgress counts as needs attention
        Chapter reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
        Assert.False(reloaded.IsUpscaled);
        // No repair enqueued
#pragma warning disable xUnit1051
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
#pragma warning restore xUnit1051
    }

    [Fact]
    public async Task CheckIntegrity_ChapterMissing_RemovesFromDbAndReturnsTrue()
    {
        await using ApplicationDbContext ctx = _db.CreateContext();

        // Arrange paths
        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "ch1.cbz",
            RelativePath = "Series/Ch1.cbz",
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);

        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Stub original metadata to avoid null and exception path
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch1", null));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        // Act - file does not exist
        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(changed);
        var inDb = await ctx.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Null(inDb);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UpscaledValid_MarksUpscaledTrue()
    {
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
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Stub metadata handling
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(true));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch1", null));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        // Act
        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(changed);
        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
        Assert.True(reloaded.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_ReportsTotalsAndCompletes()
    {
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

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        // Create 3 chapters whose files exist so they can be processed
        for (int i = 1; i <= 3; i++)
        {
            string rel = $"Series/Ch{i}.cbz";
            Directory.CreateDirectory(Path.Combine(lib.NotUpscaledLibraryPath, "Series"));
            Directory.CreateDirectory(Path.Combine(lib.UpscaledLibraryPath!, "Series"));
            File.WriteAllText(Path.Combine(lib.NotUpscaledLibraryPath, rel), "orig");
            File.WriteAllText(Path.Combine(lib.UpscaledLibraryPath!, rel), "up");

            var ch = new Chapter
            {
                FileName = $"ch{i}.cbz",
                RelativePath = rel,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(ch);
        }

        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Stub so that upscaled is considered valid and metadata OK
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(true));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch", null));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        int? total = null;
        int? current = null;
        var reporter = new SynchronousProgress<IntegrityProgress>(p =>
        {
            if (p.Total.HasValue)
            {
                total = p.Total;
            }

            if (p.Current.HasValue)
            {
                current = p.Current;
            }
        });

        // Act
        bool changed = await checker.CheckIntegrity(
            lib,
            reporter,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.True(changed);
        Assert.Equal(3, total);
        Assert.Equal(3, current);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_DifferentPages_WithProfile_EnqueuesRepair()
    {
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        // Create profile and attach to library
        var profile = new UpscalerProfile
        {
            Name = "Default",
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
            UpscalerProfile = profile,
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
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Pages differ, but can repair
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch1", null));
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci => new PageDifferenceResult(new[] { "001.png" }, Array.Empty<string>()));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        Assert.True(changed);
#pragma warning disable xUnit1051 // Mocked API doesn't accept token
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<RepairUpscaleTask>(t => t.ChapterId == chapter.Id));
#pragma warning restore xUnit1051
        // Ensure file not deleted
        Assert.True(File.Exists(Path.Combine(lib.UpscaledLibraryPath!, rel)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_DifferentPages_NoProfile_DeletesUpscaled()
    {
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        // Library without profile; also ensure manga has no preference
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
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);

        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Pages differ and cannot repair (simulate by throwing from analyze or returning differences and then exception path triggers deletion)
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch1", null));
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci => new PageDifferenceResult(Array.Empty<string>(), new[] { "X.png" }));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        Assert.True(changed);
        // Should have cleared IsUpscaled and deleted file
        await using (var verifyCtx = _db.CreateContext())
        {
            var reloaded = await verifyCtx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
            Assert.False(
                reloaded.IsUpscaled,
                "IsUpscaled should be cleared when upscaled file is missing"
            );
        }

        Assert.False(
            File.Exists(Path.Combine(lib.UpscaledLibraryPath!, rel)),
            "Upscaled file should not exist"
        );
        await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UnreadableArchive_DoesNotDeleteUpscaled(bool corrupt)
    {
        // Regression guard: an unreadable archive reports empty page lists, so it used to look
        // unrepairable and fall through to deletion — a periodic scan deleting a valid upscale
        // because a source was momentarily locked or half-written.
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
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);

        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch1", null));
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(_ =>
                corrupt
                    ? new PageDifferenceResult([], []) { Corrupt = true }
                    : new PageDifferenceResult([], []) { ReadFailed = true }
            );

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        Assert.True(changed);
        Assert.True(
            File.Exists(Path.Combine(lib.UpscaledLibraryPath!, rel)),
            "an unreadable archive must not cause the upscaled file to be deleted"
        );
        await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_DifferentPages_ExistingRepairTask_NoDuplicate()
    {
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var profile = new UpscalerProfile
        {
            Name = "Default",
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
            UpscalerProfile = profile,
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
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Insert existing RepairUpscaleTask for this chapter
        var existing = new PersistedTask
        {
            Data = new RepairUpscaleTask(chapter, profile),
            Order = 1,
        };
        ctx.PersistedTasks.Add(existing);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci => new PageDifferenceResult(new[] { "001.png" }, Array.Empty<string>()));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);
        Assert.True(changed);

        // Should not enqueue a duplicate
#pragma warning disable xUnit1051
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
#pragma warning restore xUnit1051
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UpscaledFileMissing_ClearsFlag()
    {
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
        // Create only the original, upscaled is intentionally missing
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
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Stub original metadata to avoid nulls during original integrity check
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch1", null));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        Assert.True(changed);
        await using (ApplicationDbContext verifyCtx = _db.CreateContext())
        {
            Chapter reloaded = await verifyCtx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
            Assert.False(reloaded.IsUpscaled);
        }

        Assert.False(File.Exists(Path.Combine(lib.UpscaledLibraryPath!, rel)));
        await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_DifferencesWithExtras_WithProfile_EnqueuesRepairAndKeepsFile()
    {
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var profile = new UpscalerProfile
        {
            Name = "Default",
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
            UpscalerProfile = profile,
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
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);

        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Differences are repairable (extras can be removed)
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(new ExtractedMetadata("Series", "Ch1", null));
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci => new PageDifferenceResult(Array.Empty<string>(), new[] { "extra.png" }));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        Assert.True(changed);
        // Should enqueue a repair task and keep the upscaled file
#pragma warning disable xUnit1051
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<RepairUpscaleTask>(t => t.ChapterId == chapter.Id));
#pragma warning restore xUnit1051
        Assert.True(File.Exists(Path.Combine(lib.UpscaledLibraryPath!, rel)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissing_RemovesChapter_DeletesUpscaledIfExists()
    {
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
        // Do NOT create original; create only upscaled
        File.WriteAllText(Path.Combine(lib.UpscaledLibraryPath!, rel), "up");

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
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        Assert.True(changed);
        var inDb = await ctx.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Null(inDb);
        Assert.False(File.Exists(Path.Combine(lib.UpscaledLibraryPath!, rel)));
        await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissing_RowRemovalBlocked_PreservesUpscaledArchiveAndRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create(TestDatabaseBackend.Sqlite);
        await using ApplicationDbContext ctx = await database.CreateContextAsync(ct);

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
                UpscaledLibraryPath = Path.Combine(temp, "up"),
            };
            Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
            Directory.CreateDirectory(lib.UpscaledLibraryPath!);

            string rel = Path.Combine("Series", "Ch1.cbz");
            string upscaledPath = Path.Combine(lib.UpscaledLibraryPath!, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "up", ct);

            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = rel,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            await ctx.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER block_chapter_delete BEFORE DELETE ON Chapters BEGIN SELECT RAISE(ABORT, 'blocked'); END;",
                ct
            );

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("up", await File.ReadAllTextAsync(upscaledPath, ct));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
            Assert.NotNull(reloaded);
            Assert.True(reloaded!.IsUpscaled);
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Error
                && entry.Message.Contains("Failed to remove chapter", StringComparison.Ordinal)
            );
            await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedFile_CreatesChapterEntity()
    {
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "TestLib",
            NotUpscaledLibraryPath = temp,
            IngestPaths = [new LibraryIngestPath { Path = temp }],
        };
        ctx.Libraries.Add(lib);

        // Create manga series
        var manga = new Manga
        {
            PrimaryTitle = "Test Series",
            LibraryId = lib.Id,
            Library = lib,
        };
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create an orphaned file (file exists but no chapter entity)
        string testFileName = "Chapter 001.cbz";
        string testRelativePath = Path.Join("Test Series", testFileName);
        string testFullPath = Path.Combine(temp, testRelativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(testFullPath)!);
        await File.WriteAllTextAsync(
            testFullPath,
            "test content",
            TestContext.Current.CancellationToken
        );

        // Setup mock to return the found chapter
        var foundChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                testFileName,
                testRelativePath,
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Test Series",
                    "Chapter 001",
                    "001"
                )
            );

        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundChapter }.ToAsyncEnumerable());

        // Setup upscaler service to return null (no upscaler profile)
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

        // Initially no chapters should exist
        Assert.Equal(0, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        StubStatefulMetadata(_ => new ExtractedMetadata("Test Series", "Chapter 001", "001"));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(lib, TestContext.Current.CancellationToken);

        // Should have detected and created the missing chapter entity
        Assert.True(changed);
        Assert.Equal(1, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        var createdChapter = await ctx.Chapters.FirstAsync(TestContext.Current.CancellationToken);
        Assert.Equal(testFileName, createdChapter.FileName);
        Assert.Equal(testRelativePath, createdChapter.RelativePath);
        Assert.Equal(manga.Id, createdChapter.MangaId);
        Assert.False(createdChapter.IsUpscaled); // Should be false since no upscaled variant

        // Clean up
        Directory.Delete(temp, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedOriginalAndUpscaledFiles_CreatesSingleChapterEntity()
    {
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "TestLib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
            IngestPaths = [new LibraryIngestPath { Path = temp }],
        };
        ctx.Libraries.Add(lib);

        // Create manga series
        var manga = new Manga
        {
            PrimaryTitle = "Test Series",
            LibraryId = lib.Id,
            Library = lib,
        };
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create orphaned original file
        string testFileName = "Chapter 001.cbz";
        string testRelativePath = Path.Join("Test Series", testFileName);
        string testFullPath = Path.Combine(temp, testRelativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(testFullPath)!);
        await File.WriteAllTextAsync(
            testFullPath,
            "original content",
            TestContext.Current.CancellationToken
        );

        // Create orphaned upscaled file
        string upscaledRelativePath = Path.Join("Test Series", testFileName);
        string upscaledFullPath = Path.Combine(upscaledTemp, upscaledRelativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFullPath)!);
        await File.WriteAllTextAsync(
            upscaledFullPath,
            "upscaled content",
            TestContext.Current.CancellationToken
        );

        // Setup mocks to return both found chapters
        var originalChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                testFileName,
                testRelativePath,
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Test Series",
                    "Chapter 001",
                    "001"
                )
            );

        var upscaledChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                testFileName,
                upscaledRelativePath,
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Test Series",
                    "Chapter 001",
                    "001"
                )
            );

        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { originalChapter }.ToAsyncEnumerable());

        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { upscaledChapter }.ToAsyncEnumerable());

        // Setup upscaler service to return null (no upscaler profile)
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

        StubPagesEqualOnlyFor(
            testFullPath,
            upscaledFullPath,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );

        // Initially no chapters should exist
        Assert.Equal(0, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        StubStatefulMetadata(_ => new ExtractedMetadata("Test Series", "Chapter 001", "001"));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(lib, TestContext.Current.CancellationToken);

        // Should have detected and created a single chapter entity representing both files
        Assert.True(changed);
        Assert.Equal(1, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        var createdChapter = await ctx.Chapters.FirstAsync(TestContext.Current.CancellationToken);
        Assert.Equal(testFileName, createdChapter.FileName);
        Assert.Equal(testRelativePath, createdChapter.RelativePath); // Should use canonical path
        Assert.Equal(manga.Id, createdChapter.MangaId);
        Assert.True(createdChapter.IsUpscaled); // Should be true since upscaled variant exists

        // Clean up
        Directory.Delete(temp, true);
        Directory.Delete(upscaledTemp, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedUpscaledFileWithUpscalerJson_PreservesOriginalAtRowPath()
    {
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "TestLib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
            IngestPaths = [new LibraryIngestPath { Path = temp }],
        };
        ctx.Libraries.Add(lib);

        // Create manga series
        var manga = new Manga
        {
            PrimaryTitle = "Test Series",
            LibraryId = lib.Id,
            Library = lib,
        };
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create an existing original chapter entity
        var originalChapter = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 001.cbz",
            RelativePath = Path.Join("Test Series", "Chapter 001.cbz"),
            IsUpscaled = false,
        };
        ctx.Chapters.Add(originalChapter);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create orphaned upscaled file in the wrong location (normal library path) with upscaler.json
        string testFileName = "Chapter 001.cbz";
        string testRelativePath = Path.Join("Test Series", testFileName);
        string testFullPath = Path.Combine(temp, testRelativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(testFullPath)!);
        await File.WriteAllTextAsync(
            testFullPath,
            "upscaled content",
            TestContext.Current.CancellationToken
        );

        // Setup mocks to return the found upscaled chapter
        var upscaledChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                testFileName,
                testRelativePath,
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Test Series",
                    "Chapter 001",
                    "001"
                )
            );

        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { upscaledChapter }.ToAsyncEnumerable());

        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());

        // Setup upscaler service to return upscaler profile for the upscaled file
        var upscalerProfileDto = new UpscalerProfileJsonDto
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(testFullPath, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(upscalerProfileDto));
        // Even if a self-comparison would be reported as equal, the archive at the chapter's own
        // row path is not an orphan upscale and must never be treated as one through upscaler.json.
        _metadata
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult(true));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Test Series", "Chapter 001", "001")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, logger: logger);

        bool changed = await checker.CheckIntegrity(lib, TestContext.Current.CancellationToken);

        // The original-path archive is the only copy. It must be treated conservatively as the
        // chapter's original: not moved into the upscaled root, not deleted, not marked upscaled.
        Assert.False(changed);
        await ctx.Entry(originalChapter).ReloadAsync(TestContext.Current.CancellationToken);
        Assert.False(originalChapter.IsUpscaled);
        Assert.Equal(Path.Join("Test Series", "Chapter 001.cbz"), originalChapter.RelativePath);
        Assert.True(File.Exists(testFullPath));
        Assert.Equal(
            "upscaled content",
            await File.ReadAllTextAsync(testFullPath, TestContext.Current.CancellationToken)
        );
        Assert.False(File.Exists(Path.Combine(upscaledTemp, testRelativePath)));
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
        await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        Assert.Equal(1, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains(
                "detected as upscaled; treating conservatively as the chapter's original",
                StringComparison.Ordinal
            )
        );
        await _upscalerJsonHandling
            .DidNotReceive()
            .ReadUpscalerJsonAsync(testFullPath, Arg.Any<CancellationToken>());

        // Clean up
        Directory.Delete(temp, true);
        Directory.Delete(upscaledTemp, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedUpscaledFileWithoutOriginal_SkipsProcessing()
    {
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "TestLib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
            IngestPaths = [new LibraryIngestPath { Path = temp }],
        };
        ctx.Libraries.Add(lib);

        // Create manga series but NO original chapter
        var manga = new Manga
        {
            PrimaryTitle = "Test Series",
            LibraryId = lib.Id,
            Library = lib,
        };
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create orphaned upscaled file in upscaled library path
        string testFileName = "Chapter 001.cbz";
        string testRelativePath = Path.Join("Test Series", testFileName);
        string upscaledFullPath = Path.Combine(upscaledTemp, testRelativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFullPath)!);
        await File.WriteAllTextAsync(
            upscaledFullPath,
            "upscaled content",
            TestContext.Current.CancellationToken
        );

        // Setup mocks to return only the upscaled chapter
        var upscaledChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                testFileName,
                testRelativePath,
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Test Series",
                    "Chapter 001",
                    "001"
                )
            );

        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());

        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { upscaledChapter }.ToAsyncEnumerable());

        // Setup upscaler service to return null (no upscaler profile)
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

        // Initially only manga exists, no chapters
        Assert.Equal(0, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(lib, TestContext.Current.CancellationToken);

        // Should NOT have created a chapter entity because there's no original
        Assert.False(changed);
        Assert.Equal(0, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        // Should not have tried to move any files
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());

        // Clean up
        Directory.Delete(temp, true);
        Directory.Delete(upscaledTemp, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedUpscaledFileInUpscaledFolder_DetectedByPath()
    {
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "TestLib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
            IngestPaths = [new LibraryIngestPath { Path = temp }],
        };
        ctx.Libraries.Add(lib);

        // Create manga series
        var manga = new Manga
        {
            PrimaryTitle = "Test Series",
            LibraryId = lib.Id,
            Library = lib,
        };
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create orphaned original and upscaled files (both orphaned)
        string testFileName = "Chapter 001.cbz";
        string testRelativePath = Path.Join("Test Series", testFileName);

        // Original file
        string originalFullPath = Path.Combine(temp, testRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFullPath)!);
        await File.WriteAllTextAsync(
            originalFullPath,
            "original content",
            TestContext.Current.CancellationToken
        );

        // Upscaled file in upscaled library path
        string upscaledFullPath = Path.Combine(upscaledTemp, testRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFullPath)!);
        await File.WriteAllTextAsync(
            upscaledFullPath,
            "upscaled content",
            TestContext.Current.CancellationToken
        );

        // Setup mocks to return both chapters
        var originalChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                testFileName,
                testRelativePath,
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Test Series",
                    "Chapter 001",
                    "001"
                )
            );

        var upscaledChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                testFileName,
                testRelativePath,
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Test Series",
                    "Chapter 001",
                    "001"
                )
            );

        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { originalChapter }.ToAsyncEnumerable());

        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { upscaledChapter }.ToAsyncEnumerable());

        // Setup upscaler service to return null for original, profile for upscaled
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(originalFullPath, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(upscaledFullPath, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

        StubPagesEqualOnlyFor(
            originalFullPath,
            upscaledFullPath,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );

        // Initially no chapters should exist
        Assert.Equal(0, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        StubStatefulMetadata(_ => new ExtractedMetadata("Test Series", "Chapter 001", "001"));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(lib, TestContext.Current.CancellationToken);

        // Should have detected and created a single chapter entity representing both files
        Assert.True(changed);
        Assert.Equal(1, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        var createdChapter = await ctx.Chapters.FirstAsync(TestContext.Current.CancellationToken);
        Assert.Equal(testFileName, createdChapter.FileName);
        Assert.Equal(testRelativePath, createdChapter.RelativePath);
        Assert.Equal(manga.Id, createdChapter.MangaId);
        Assert.True(createdChapter.IsUpscaled); // Should be true since upscaled variant exists

        // Should not have moved any files (upscaled file is already in correct location)
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());

        // Clean up
        Directory.Delete(temp, true);
        Directory.Delete(upscaledTemp, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedFileWithFileMovement_MovesFileToCorrectLocation()
    {
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "TestLib",
            NotUpscaledLibraryPath = temp,
            IngestPaths = [new LibraryIngestPath { Path = temp }],
        };
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Correct Series",
            Library = lib,
            LibraryId = lib.Id,
        };
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create orphaned file in wrong location (no series directory structure)
        string wrongLocationFile = Path.Combine(temp, "Chapter 001.cbz");
        await File.WriteAllTextAsync(
            wrongLocationFile,
            "test content",
            TestContext.Current.CancellationToken
        );

        // Setup mocks to return the orphaned chapter with correct series name
        var orphanedChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                "Chapter 001.cbz",
                "Chapter 001.cbz", // No series folder in path
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Correct Series",
                    "Chapter 001",
                    "001"
                )
            );

        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { orphanedChapter }.ToAsyncEnumerable());

        StubStatefulMetadata(_ => new ExtractedMetadata("Correct Series", "Chapter 001", "001"));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(lib, TestContext.Current.CancellationToken);

        // Should have moved file and created chapter entity
        Assert.True(changed);
        Assert.Equal(1, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        var createdChapter = await ctx
            .Chapters.Include(c => c.Manga)
            .FirstAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Correct Series", createdChapter.Manga.PrimaryTitle);
        Assert.Equal("Correct Series/Chapter 001.cbz", createdChapter.RelativePath);

        // Verify file was moved to correct location
        Assert.False(File.Exists(wrongLocationFile));
        Assert.True(File.Exists(Path.Combine(temp, "Correct Series", "Chapter 001.cbz")));

        // Clean up
        Directory.Delete(temp, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedFileWithTitleNeedingEscape_RelocatesUnderEscapedDirectory()
    {
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "EscapedTitleLib",
            NotUpscaledLibraryPath = temp,
            IngestPaths = [new LibraryIngestPath { Path = temp }],
        };
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        const string title = "Fate/stay night";
        var manga = new Manga
        {
            PrimaryTitle = title,
            Library = lib,
            LibraryId = lib.Id,
        };
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The title must actually need escaping, or this test would pass without testing anything.
        Assert.NotEqual(title, PathEscaper.EscapeFileName(title));

        string orphanedFile = Path.Combine(temp, "Wrong Place", "Chapter 001.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(orphanedFile)!);
        await File.WriteAllTextAsync(
            orphanedFile,
            "test content",
            TestContext.Current.CancellationToken
        );

        var orphanedChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                "Chapter 001.cbz",
                Path.GetRelativePath(temp, orphanedFile),
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    title,
                    "Chapter 001",
                    "001"
                )
            );

        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { orphanedChapter }.ToAsyncEnumerable());

        StubStatefulMetadata(_ => new ExtractedMetadata("Fate/stay night", "Chapter 001", "001"));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(lib, TestContext.Current.CancellationToken);

        Assert.True(changed);
        var createdChapter = await ctx
            .Chapters.Include(c => c.Manga)
            .FirstAsync(TestContext.Current.CancellationToken);
        Assert.Equal(title, createdChapter.Manga.PrimaryTitle);

        string expectedRelativePath = Path.Combine(
            PathEscaper.EscapeDirectoryName(title),
            "Chapter 001.cbz"
        );
        Assert.Equal(expectedRelativePath, createdChapter.RelativePath);

        string expectedPath = Path.Combine(temp, expectedRelativePath);
        Assert.False(File.Exists(orphanedFile));
        Assert.True(File.Exists(expectedPath));
        Assert.Equal(expectedPath, ChapterArchivePath.In(createdChapter, temp));

        // The raw title must not become a directory hierarchy: "Fate/stay night" would create a
        // "Fate" folder, and the chapter would then be unfindable by the merge and revert code.
        Assert.False(Directory.Exists(Path.Combine(temp, "Fate")));

        Directory.Delete(temp, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedFileWithDuplicate_DeletesOrphanedFile()
    {
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "TestLib",
            NotUpscaledLibraryPath = temp,
            IngestPaths = [new LibraryIngestPath { Path = temp }],
        };
        ctx.Libraries.Add(lib);

        // Create existing manga and chapter entity
        var manga = new Manga
        {
            PrimaryTitle = "Test Series",
            LibraryId = lib.Id,
            Library = lib,
        };
        ctx.MangaSeries.Add(manga);

        var existingChapter = new Chapter
        {
            FileName = "Chapter 001.cbz",
            RelativePath = "Test Series/Chapter 001.cbz",
            Manga = manga,
            MangaId = manga.Id,
            IsUpscaled = false,
        };
        ctx.Chapters.Add(existingChapter);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create the legitimate file
        string legitimateFile = Path.Combine(temp, "Test Series", "Chapter 001.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(legitimateFile)!);
        await File.WriteAllTextAsync(
            legitimateFile,
            "legitimate content",
            TestContext.Current.CancellationToken
        );

        // Create orphaned duplicate file in wrong location with identical bytes
        string orphanedFile = Path.Combine(temp, "Wrong Location", "Chapter 001.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(orphanedFile)!);
        await File.WriteAllTextAsync(
            orphanedFile,
            "legitimate content",
            TestContext.Current.CancellationToken
        );

        var orphanedChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                "Chapter 001.cbz",
                Path.GetRelativePath(temp, orphanedFile),
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Test Series",
                    "Chapter 001",
                    "001"
                )
            );

        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { orphanedChapter }.ToAsyncEnumerable());

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(lib, TestContext.Current.CancellationToken);

        // Should have detected and deleted duplicate
        Assert.True(changed);
        Assert.Equal(1, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken)); // Still only one chapter

        // Verify orphaned file was deleted, legitimate file remains
        Assert.False(File.Exists(orphanedFile));
        Assert.True(File.Exists(legitimateFile));

        // Clean up
        Directory.Delete(temp, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedFileWithMetadataFix_FixesSeriesTitle()
    {
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "TestLib",
            NotUpscaledLibraryPath = temp,
            IngestPaths = [new LibraryIngestPath { Path = temp }],
        };
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Correct Series",
            Library = lib,
            LibraryId = lib.Id,
        };
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create orphaned file with wrong series title in folder structure
        string orphanedFile = Path.Combine(temp, "Wrong Series Name", "Chapter 001.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(orphanedFile)!);
        await File.WriteAllTextAsync(
            orphanedFile,
            "content",
            TestContext.Current.CancellationToken
        );

        var testChapter =
            new MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.FoundChapter(
                "Chapter 001.cbz",
                Path.GetRelativePath(temp, orphanedFile),
                MangaIngestWithUpscaling.Shared.Services.ChapterRecognition.ChapterStorageType.Cbz,
                new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                    "Correct Series",
                    "Chapter 001",
                    "001"
                )
            );

        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { testChapter }.ToAsyncEnumerable());

        // Mock metadata reading to return wrong series title initially
        var wrongMetadata =
            new MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata(
                "Wrong Series Name",
                "Chapter 001",
                "001"
            );
        StubStatefulMetadata(_ => new ExtractedMetadata("Wrong Series Name", "Chapter 001", "001"));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(lib, TestContext.Current.CancellationToken);

        // Should have created chapter with correct series title
        Assert.True(changed);
        Assert.Equal(1, await ctx.Chapters.CountAsync(TestContext.Current.CancellationToken));

        var createdChapter = await ctx
            .Chapters.Include(c => c.Manga)
            .FirstAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Correct Series", createdChapter.Manga.PrimaryTitle);

        // Verify metadata was written with corrected series title
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                Arg.Any<string>(),
                Arg.Is<MangaIngestWithUpscaling.Shared.Services.MetadataHandling.ExtractedMetadata>(
                    m => m.Series == "Correct Series"
                )
            );

        // Clean up
        Directory.Delete(temp, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SplitAppliedWithNoFindings_ZeroSplitsDetected_DoesNotReset()
    {
        // This tests the fix for the bug where chapters with zero detected splits
        // were continuously re-enqueued for detection on every integrity check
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
        File.WriteAllText(Path.Combine(lib.NotUpscaledLibraryPath, rel), "orig");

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
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create a split state showing detection was run (LastProcessedDetectorVersion > 0)
        // but no splits were found, and status is Applied (meaning ApplySplits was called and completed)
        var splitState = new ChapterSplitProcessingState
        {
            ChapterId = chapter.Id,
            Status = SplitProcessingStatus.Applied,
            LastProcessedDetectorVersion = 1, // Detection was run
            LastAppliedDetectorVersion = 1, // And "applied" (even though there were no splits)
        };
        ctx.ChapterSplitProcessingStates.Add(splitState);
        // Importantly: NO StripSplitFindings are added (because no splits were detected)
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Clear the change tracker to ensure the context is clean before integrity checking
        ctx.ChangeTracker.Clear();

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        // Should return false (no correction needed) because this is a valid state:
        // detection was run, found no splits, and "applied" nothing
        Assert.False(changed);

        // Verify the split state was NOT modified
        var reloadedState = await ctx
            .ChapterSplitProcessingStates.AsNoTracking()
            .FirstAsync(s => s.ChapterId == chapter.Id, TestContext.Current.CancellationToken);
        Assert.Equal(SplitProcessingStatus.Applied, reloadedState.Status);
        Assert.Equal(1, reloadedState.LastProcessedDetectorVersion);
        Assert.Equal(1, reloadedState.LastAppliedDetectorVersion);

        // Verify no detection tasks were enqueued
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<DetectSplitCandidatesTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SplitStuckAtProcessingWithNoLiveTask_ResetsToDetected()
    {
        // Regression guard: canceling or removing a queued ApplySplitsTask left the chapter at
        // Processing forever (the pill spins and there is no Retry). A Processing state with no live
        // apply/detection task is stale and must be reset.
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
        File.WriteAllText(Path.Combine(lib.NotUpscaledLibraryPath, rel), "orig");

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
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        ctx.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                Status = SplitProcessingStatus.Processing,
                LastProcessedDetectorVersion = 1,
            }
        );
        ctx.StripSplitFindings.Add(
            new StripSplitFinding
            {
                ChapterId = chapter.Id,
                PageFileName = "001",
                DetectorVersion = 1,
                SplitJson = "{}",
                CreatedAt = DateTime.UtcNow,
            }
        );
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        ctx.ChangeTracker.Clear();

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        Assert.True(changed);
        var reloadedState = await ctx
            .ChapterSplitProcessingStates.AsNoTracking()
            .FirstAsync(s => s.ChapterId == chapter.Id, TestContext.Current.CancellationToken);
        Assert.Equal(SplitProcessingStatus.Detected, reloadedState.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SplitAppliedWithNoFindings_NeverDetected_ResetsToDetected()
    {
        // This tests that truly corrupted states (Applied with no findings and no detection)
        // are still corrected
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
        File.WriteAllText(Path.Combine(lib.NotUpscaledLibraryPath, rel), "orig");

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
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create a corrupted split state: Applied but detection was NEVER run (LastProcessedDetectorVersion = 0)
        var splitState = new ChapterSplitProcessingState
        {
            ChapterId = chapter.Id,
            Status = SplitProcessingStatus.Applied,
            LastProcessedDetectorVersion = 0, // Detection was NEVER run
            LastAppliedDetectorVersion = 0,
        };
        ctx.ChapterSplitProcessingStates.Add(splitState);
        // No findings (correctly, since detection never ran)
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Clear the change tracker to ensure the context is clean before integrity checking
        ctx.ChangeTracker.Clear();

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));

        var checker = new LibraryIntegrityChecker(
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
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );

        bool changed = await checker.CheckIntegrity(chapter, TestContext.Current.CancellationToken);

        // Should return true (correction made) because this is truly corrupted
        Assert.True(changed);

        // Verify the split state was reset to Detected
        var reloadedState = await ctx
            .ChapterSplitProcessingStates.AsNoTracking()
            .FirstAsync(s => s.ChapterId == chapter.Id, TestContext.Current.CancellationToken);
        Assert.Equal(SplitProcessingStatus.Detected, reloadedState.Status);
        Assert.Equal(0, reloadedState.LastAppliedDetectorVersion);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PagesEqualSafeAsync_IdenticalPaths_RefusesComparisonAndReturnsFalse()
    {
        // Regression guard: PagesEqualSafeAsync must refuse to compare an archive with itself
        // before calling metadataHandling.PagesEqualAsync, even when the stub would answer true.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.GetFullPath(Path.Combine(temp, "Series", "Ch1.cbz"));
            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            LibraryIntegrityChecker checker = CreateChecker(ctx);

            bool result = await checker.PagesEqualSafeAsync(path, path);

            Assert.False(result);
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private LibraryIntegrityChecker CreateChecker(
        ApplicationDbContext ctx,
        IFileSystem? fileSystem = null,
        ILogger<LibraryIntegrityChecker>? logger = null,
        IMetadataHandlingService? metadata = null,
        IDbContextFactory<ApplicationDbContext>? factory = null,
        IChapterInIngestRecognitionService? chapterRecognition = null,
        IOptions<IntegrityCheckerConfig>? options = null
    )
    {
        IFileSystem effectiveFileSystem = fileSystem ?? _fileSystem;
        ILogger<LibraryIntegrityChecker> effectiveLogger = logger
            ?? NullLogger<LibraryIntegrityChecker>.Instance;
        IMetadataHandlingService effectiveMetadata = metadata ?? _metadata;
        return new LibraryIntegrityChecker(
            ctx,
            factory ?? _factory,
            effectiveMetadata,
            chapterRecognition ?? _chapterRecognition,
            new ChapterProcessingService(
                ctx,
                _upscalerJsonHandling,
                effectiveFileSystem,
                Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
                NullLogger<ChapterProcessingService>.Instance
            ),
            _taskQueue,
            _cbzConverter,
            effectiveLogger,
            options ?? _options,
            _splitCoordinator,
            new SplitProcessingStateManager(ctx, NullLogger<SplitProcessingStateManager>.Instance),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>()
        );
    }

    private void StubPagesEqualOnlyFor(
        string expectedOriginal,
        string expectedUpscaled,
        bool resultForExpectedPair,
        bool resultForOtherPairs
    )
    {
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci =>
            {
                string? first = ci.ArgAt<string?>(0);
                string? second = ci.ArgAt<string?>(1);
                bool matches =
                    first is not null
                    && second is not null
                    && string.Equals(
                        NormalizePath(first),
                        NormalizePath(expectedOriginal),
                        StringComparison.Ordinal
                    )
                    && string.Equals(
                        NormalizePath(second),
                        NormalizePath(expectedUpscaled),
                        StringComparison.Ordinal
                    );
                return Task.FromResult(matches ? resultForExpectedPair : resultForOtherPairs);
            });
    }

    private void StubStatefulMetadata(
        Func<string, ExtractedMetadata> initialRead,
        Action<string>? onWrite = null
    )
    {
        var state = new System.Collections.Concurrent.ConcurrentDictionary<
            string,
            ExtractedMetadata
        >(StringComparer.Ordinal);
        string Key(string path)
        {
            try
            {
                return NormalizePath(path);
            }
            catch
            {
                return path;
            }
        }

        ExtractedMetadata Resolve(string path) =>
            state.TryGetValue(Key(path), out ExtractedMetadata? updated)
                ? updated
                : initialRead(path);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci => Task.FromResult(Resolve(ci.Arg<string>())));
        _metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(new ComicInfoReadResult(true, Resolve(ci.Arg<string>())))
            );
        _metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(ci =>
            {
                string path = ci.ArgAt<string>(0);
                state[Key(path)] = ci.ArgAt<ExtractedMetadata>(1);
                onWrite?.Invoke(path);
                return Task.CompletedTask;
            });
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool TryCreateLink(Action create)
    {
        try
        {
            create();
            return true;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            return false;
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ExistingUpscaleTask_CanonicalUpToDate_AdoptsInsteadOfMaybeInProgress()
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

        string rel = Path.Combine("Series", "Ch1.cbz");
        Directory.CreateDirectory(Path.Combine(lib.NotUpscaledLibraryPath, "Series"));
        Directory.CreateDirectory(Path.Combine(lib.UpscaledLibraryPath!, "Series"));
        await File.WriteAllTextAsync(Path.Combine(lib.NotUpscaledLibraryPath, rel), "orig", ct);
        await File.WriteAllTextAsync(Path.Combine(lib.UpscaledLibraryPath!, rel), "up", ct);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        var profile = new UpscalerProfile
        {
            Name = "P",
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
            ScalingFactor = ScaleFactor.TwoX,
        };
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var pendingTask = new PersistedTask
        {
            Data = new UpscaleTask(chapter, profile),
            Order = 1,
            Status = PersistedTaskStatus.Pending,
        };
        ctx.PersistedTasks.Add(pendingTask);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            Path.Combine(lib.NotUpscaledLibraryPath, rel),
            Path.Combine(lib.UpscaledLibraryPath!, rel),
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        var task = await ctx
            .PersistedTasks.AsNoTracking()
            .FirstAsync(t => t.Id == pendingTask.Id, ct);
        Assert.Equal(PersistedTaskStatus.Pending, task.Status);
#pragma warning disable xUnit1051
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<UpscaleTask>());
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
#pragma warning restore xUnit1051
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedUpscaledOldTitle_AdoptedForExistingChapter_WithPendingTask()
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

        var profile = new UpscalerProfile
        {
            Name = "P",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalPath = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "orig", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        ctx.UpscalerProfiles.Add(profile);
        await ctx.SaveChangesAsync(ct);

        string oldUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, "Old Title", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledFull)!);
        await File.WriteAllTextAsync(oldUpscaledFull, "upscaled content", ct);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);

        var pendingTask = new PersistedTask
        {
            Data = new UpscaleTask(chapter, profile),
            Order = 1,
            Status = PersistedTaskStatus.Pending,
        };
        ctx.PersistedTasks.Add(pendingTask);
        await ctx.SaveChangesAsync(ct);

        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());

        var dto = new UpscalerProfileJsonDto
        {
            Name = "P",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
        };
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(oldUpscaledFull, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(dto));
        StubPagesEqualOnlyFor(
            originalPath,
            oldUpscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        StubStatefulMetadata(path =>
            string.Equals(path, canonicalUpscaledFull, StringComparison.Ordinal)
                ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                : new ExtractedMetadata("New Title", "Chapter 1", "1")
        );

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.False(File.Exists(oldUpscaledFull));
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.Equal("upscaled content", await File.ReadAllTextAsync(canonicalUpscaledFull, ct));
        Assert.False(Directory.Exists(Path.Combine(lib.UpscaledLibraryPath!, "Old Title")));

        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(profile.Id, reloaded.UpscalerProfileId);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                canonicalUpscaledFull,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );

        var task = await ctx
            .PersistedTasks.AsNoTracking()
            .FirstAsync(t => t.Id == pendingTask.Id, ct);
        Assert.Equal(PersistedTaskStatus.Pending, task.Status);
#pragma warning disable xUnit1051
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<UpscaleTask>());
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
#pragma warning restore xUnit1051
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_StaleDuplicateUpscaledOrphan_DeletedAndNonEmptyDirPreserved()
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

        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalPath = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaled = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaled)!);
        await File.WriteAllTextAsync(originalPath, "orig", ct);
        await File.WriteAllTextAsync(canonicalUpscaled, "canonical up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string oldDir = Path.Combine(lib.UpscaledLibraryPath!, "Old Title");
        string stalePath = Path.Combine(oldDir, "Ch1.cbz");
        Directory.CreateDirectory(oldDir);
        await File.WriteAllTextAsync(stalePath, "canonical up", ct);
        string unrelatedPath = Path.Combine(oldDir, "keep.txt");
        await File.WriteAllTextAsync(unrelatedPath, "unrelated", ct);

        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalPath,
            canonicalUpscaled,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.False(File.Exists(stalePath));
        Assert.True(File.Exists(canonicalUpscaled));
        Assert.True(File.Exists(unrelatedPath));
        Assert.True(Directory.Exists(oldDir));
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_StaleDuplicateUpscaledOrphan_EmptyOldDirRemoved()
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

        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalPath = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaled = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaled)!);
        await File.WriteAllTextAsync(originalPath, "orig", ct);
        await File.WriteAllTextAsync(canonicalUpscaled, "canonical up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string oldDir = Path.Combine(lib.UpscaledLibraryPath!, "Old Title");
        string stalePath = Path.Combine(oldDir, "Ch1.cbz");
        Directory.CreateDirectory(oldDir);
        await File.WriteAllTextAsync(stalePath, "canonical up", ct);

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Title", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalPath,
            canonicalUpscaled,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.False(File.Exists(stalePath));
        Assert.False(Directory.Exists(oldDir));
        Assert.True(File.Exists(canonicalUpscaled));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_AmbiguousOrphanWithConflictingMetadataAndPath_LeftUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        ctx.Libraries.Add(lib);
        var mangaA = new Manga { PrimaryTitle = "Alpha", Library = lib };
        var mangaB = new Manga { PrimaryTitle = "Beta", Library = lib };
        mangaB.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Path", Manga = mangaB });
        ctx.MangaSeries.Add(mangaA);
        ctx.MangaSeries.Add(mangaB);
        await ctx.SaveChangesAsync(ct);

        string orphanPath = Path.Combine(temp, "Old Path", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(orphanPath)!);
        await File.WriteAllTextAsync(orphanPath, "content", ct);

        var found = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Path", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Alpha", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { found }.ToAsyncEnumerable());

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.False(changed);
        Assert.True(File.Exists(orphanPath));
        Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
        Assert.Equal(2, await ctx.MangaSeries.CountAsync(ct));
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UnknownOriginalOrphan_LeftUntouchedAndNoGhostSeries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        ctx.Libraries.Add(lib);
        var existing = new Manga { PrimaryTitle = "Existing", Library = lib };
        ctx.MangaSeries.Add(existing);
        await ctx.SaveChangesAsync(ct);

        string orphanPath = Path.Combine(temp, "Mystery", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(orphanPath)!);
        await File.WriteAllTextAsync(orphanPath, "content", ct);

        var found = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Mystery", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Unknown Series", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { found }.ToAsyncEnumerable());

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.False(changed);
        Assert.True(File.Exists(orphanPath));
        Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
        Assert.Equal(1, await ctx.MangaSeries.CountAsync(ct));
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UnknownUpscaledOnlyOrphan_LeftUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
        };
        Directory.CreateDirectory(temp);
        ctx.Libraries.Add(lib);
        var existing = new Manga { PrimaryTitle = "Existing", Library = lib };
        ctx.MangaSeries.Add(existing);
        await ctx.SaveChangesAsync(ct);

        string orphanPath = Path.Combine(upscaledTemp, "Ghost", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(orphanPath)!);
        await File.WriteAllTextAsync(orphanPath, "upscaled", ct);

        var found = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Ghost", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Unknown Series", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { found }.ToAsyncEnumerable());

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.False(changed);
        Assert.True(File.Exists(orphanPath));
        Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
        Assert.Equal(1, await ctx.MangaSeries.CountAsync(ct));
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_DifferingOrphanOriginal_PreservedAlongsideExistingOriginal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        ctx.Libraries.Add(lib);
        var manga = new Manga { PrimaryTitle = "Test Series", Library = lib };
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        var existingChapter = new Chapter
        {
            FileName = "Chapter 001.cbz",
            RelativePath = Path.Combine("Test Series", "Chapter 001.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        ctx.Chapters.Add(existingChapter);
        await ctx.SaveChangesAsync(ct);

        string legitimateFile = Path.Combine(temp, "Test Series", "Chapter 001.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(legitimateFile)!);
        await File.WriteAllTextAsync(legitimateFile, "legitimate content", ct);

        string orphanFile = Path.Combine(temp, "Wrong Location", "Chapter 001.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(orphanFile)!);
        await File.WriteAllTextAsync(orphanFile, "different orphan content", ct);

        var found = new FoundChapter(
            "Chapter 001.cbz",
            Path.Combine("Wrong Location", "Chapter 001.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Test Series", "Chapter 001", "001")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { found }.ToAsyncEnumerable());
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Test Series", "Chapter 001", "001")));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.False(changed);
        Assert.True(File.Exists(orphanFile));
        Assert.True(File.Exists(legitimateFile));
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanedOriginalAndUpscaledUnderOldTitle_InductedAndMetadataCorrected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
        };
        Directory.CreateDirectory(temp);
        ctx.Libraries.Add(lib);

        var profile = new UpscalerProfile
        {
            Name = "P",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        ctx.UpscalerProfiles.Add(profile);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string oldOriginalPath = Path.Combine(temp, oldRelative);
        string oldUpscaledPath = Path.Combine(upscaledTemp, oldRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledPath)!);
        await File.WriteAllTextAsync(oldOriginalPath, "orig content", ct);
        await File.WriteAllTextAsync(oldUpscaledPath, "up content", ct);

        var foundOriginal = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundOriginal }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());

        var dto = new UpscalerProfileJsonDto
        {
            Name = "P",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
        };
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(oldUpscaledPath, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(dto));
        StubPagesEqualOnlyFor(
            Path.Combine(temp, "New Title", "Ch1.cbz"),
            oldUpscaledPath,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        StubStatefulMetadata(_ => new ExtractedMetadata("Old Title", "Chapter 1", "1"));

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string newOriginalPath = Path.Combine(temp, canonicalRelative);
        string newUpscaledPath = Path.Combine(upscaledTemp, canonicalRelative);
        Assert.False(File.Exists(oldOriginalPath));
        Assert.False(File.Exists(oldUpscaledPath));
        Assert.True(File.Exists(newOriginalPath));
        Assert.True(File.Exists(newUpscaledPath));
        Assert.Equal("orig content", await File.ReadAllTextAsync(newOriginalPath, ct));
        Assert.Equal("up content", await File.ReadAllTextAsync(newUpscaledPath, ct));
        Assert.False(Directory.Exists(Path.Combine(temp, "Old Title")));
        Assert.False(Directory.Exists(Path.Combine(upscaledTemp, "Old Title")));

        var created = await ctx.Chapters.Include(c => c.Manga).FirstAsync(ct);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.Equal(manga.Id, created.MangaId);
        Assert.Equal("Ch1.cbz", created.FileName);
        Assert.Equal(canonicalRelative, created.RelativePath);
        Assert.True(created.IsUpscaled);
        Assert.Equal(profile.Id, created.UpscalerProfileId);

        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                newOriginalPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                newUpscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalRowOldTitlePath_RepairedWithoutDeletingChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string oldPath = Path.Combine(temp, oldRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        await File.WriteAllTextAsync(oldPath, "orig", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRelative,
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        string newRelative = Path.Combine("New Title", "Ch1.cbz");
        string newPath = Path.Combine(temp, newRelative);
        Assert.True(File.Exists(newPath));
        Assert.False(File.Exists(oldPath));
        Assert.False(Directory.Exists(Path.Combine(temp, "Old Title")));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(newRelative, reloaded.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalRowOldTitleMissingFileAtCanonical_RepairedWithoutDeletingChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string canonicalPath = Path.Combine(temp, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalPath)!);
        await File.WriteAllTextAsync(canonicalPath, "orig", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRelative,
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(canonicalPath));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalFilenamePathMismatch_RepairedWithoutDeletingChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string wrongRelative = Path.Combine("New Title", "Wrong.cbz");
        string actualRelative = Path.Combine("New Title", "Ch1.cbz");
        string actualPath = Path.Combine(temp, actualRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(actualPath)!);
        await File.WriteAllTextAsync(actualPath, "orig", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = wrongRelative,
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(actualPath));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(actualRelative, reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissingWithAmbiguousAlternates_KeepsChapterAndFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old One", Manga = manga });
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Two", Manga = manga });
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Missing", "Ch1.cbz"),
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string oldOnePath = Path.Combine(temp, "Old One", "Ch1.cbz");
        string oldTwoPath = Path.Combine(temp, "Old Two", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(oldOnePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldTwoPath)!);
        await File.WriteAllTextAsync(oldOnePath, "one", ct);
        await File.WriteAllTextAsync(oldTwoPath, "two", ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(oldOnePath));
        Assert.True(File.Exists(oldTwoPath));
        Assert.Equal("one", await File.ReadAllTextAsync(oldOnePath, ct));
        Assert.Equal("two", await File.ReadAllTextAsync(oldTwoPath, ct));
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(Path.Combine("Missing", "Ch1.cbz"), reloaded.RelativePath);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalStaleSeriesMetadata_Corrected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string rel = Path.Combine("New Title", "Ch1.cbz");
        string full = Path.Combine(temp, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, "orig", ct);
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubStatefulMetadata(_ => new ExtractedMetadata("Old Title", "Chapter 1", "1"));
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("Original: Corrected", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains("Could not correct metadata", StringComparison.Ordinal)
            || entry.Message.Contains("treating the chapter as invalid", StringComparison.Ordinal)
            || entry.Message.Contains("reporting the chapter as invalid", StringComparison.Ordinal)
        );
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(full, Arg.Is<ExtractedMetadata>(m => m.Series == "New Title"));
        ComicInfoReadResult read = await _metadata.ReadComicInfoAsync(full);
        Assert.True(read.HasComicInfo);
        Assert.Equal("New Title", read.Metadata.Series);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UpscaledStaleSeriesMetadata_Corrected()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string rel = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        string upscaledFull = Path.Combine(lib.UpscaledLibraryPath!, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(upscaledFull, "up", ct);
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            upscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        StubStatefulMetadata(path =>
            string.Equals(path, upscaledFull, StringComparison.Ordinal)
                ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                : new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("Upscaled: Corrected", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains("Could not correct metadata", StringComparison.Ordinal)
            || entry.Message.Contains("treating the chapter as invalid", StringComparison.Ordinal)
            || entry.Message.Contains("reporting the chapter as invalid", StringComparison.Ordinal)
        );
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                upscaledFull,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
        ComicInfoReadResult read = await _metadata.ReadComicInfoAsync(upscaledFull);
        Assert.True(read.HasComicInfo);
        Assert.Equal("New Title", read.Metadata.Series);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UpscaledMissing_AlternateOldTitleRelocatedAndAdopted()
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
        var profile = new UpscalerProfile
        {
            Name = "P",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string rel = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        string oldUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, "Old Title", "Ch1.cbz");
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "up", ct);
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        ctx.UpscalerProfiles.Add(profile);
        await ctx.SaveChangesAsync(ct);

        var dto = new UpscalerProfileJsonDto
        {
            Name = "P",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
        };
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(oldUpscaledFull, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(dto));
        StubPagesEqualOnlyFor(
            originalFull,
            oldUpscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        StubStatefulMetadata(path =>
            string.Equals(path, canonicalUpscaledFull, StringComparison.Ordinal)
                ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                : new ExtractedMetadata("New Title", "Chapter 1", "1")
        );

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.False(File.Exists(oldUpscaledFull));
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.False(Directory.Exists(Path.Combine(lib.UpscaledLibraryPath!, "Old Title")));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(profile.Id, reloaded.UpscalerProfileId);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                canonicalUpscaledFull,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_CanonicalUpscaleExists_AdoptsTargetAndDeletesStaleSource()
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
        var profile = new UpscalerProfile
        {
            Name = "P",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string rel = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, rel);
        string oldUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, "Old Dir", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaledFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(canonicalUpscaledFull, "canonical up", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "canonical up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        ctx.UpscalerProfiles.Add(profile);
        await ctx.SaveChangesAsync(ct);

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Dir", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());

        var dto = new UpscalerProfileJsonDto
        {
            Name = "P",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
        };
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(oldUpscaledFull, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(dto));
        StubPagesEqualOnlyFor(
            originalFull,
            canonicalUpscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        StubStatefulMetadata(path =>
            string.Equals(path, canonicalUpscaledFull, StringComparison.Ordinal)
                ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                : new ExtractedMetadata("New Title", "Chapter 1", "1")
        );

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.Equal("canonical up", await File.ReadAllTextAsync(canonicalUpscaledFull, ct));
        Assert.False(File.Exists(oldUpscaledFull));
        Assert.False(Directory.Exists(Path.Combine(lib.UpscaledLibraryPath!, "Old Dir")));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(profile.Id, reloaded.UpscalerProfileId);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                canonicalUpscaledFull,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalPathTargetExistsWithDifferentContent_PreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string oldPath = Path.Combine(temp, oldRelative);
        string canonicalPath = Path.Combine(temp, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalPath)!);
        await File.WriteAllTextAsync(oldPath, "old content", ct);
        await File.WriteAllTextAsync(canonicalPath, "canonical content", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRelative,
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx);
        await checker.CheckIntegrity(chapter, ct);

        Assert.True(File.Exists(oldPath));
        Assert.True(File.Exists(canonicalPath));
        Assert.Equal("old content", await File.ReadAllTextAsync(oldPath, ct));
        Assert.Equal("canonical content", await File.ReadAllTextAsync(canonicalPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(oldRelative, reloaded.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_InductionCanonicalTargetExistsDiffering_PreservesBothAndSkipsCreation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        string oldRelative = Path.Combine("Old Dir", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string sourcePath = Path.Combine(temp, oldRelative);
        string targetPath = Path.Combine(temp, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(sourcePath, "source content", ct);
        await File.WriteAllTextAsync(targetPath, "different target content", ct);

        var found = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { found }.ToAsyncEnumerable());

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.False(changed);
        Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("source content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.Equal("different target content", await File.ReadAllTextAsync(targetPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_InductionCanonicalTargetExistsIdentical_CreatesChapterAndLeavesSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        string oldRelative = Path.Combine("Old Dir", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string sourcePath = Path.Combine(temp, oldRelative);
        string targetPath = Path.Combine(temp, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(sourcePath, "same content", ct);
        await File.WriteAllTextAsync(targetPath, "same content", ct);

        var found = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { found }.ToAsyncEnumerable());

        StubStatefulMetadata(_ => new ExtractedMetadata("New Title", "Chapter 1", "1"));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        var created = await ctx.Chapters.FirstAsync(ct);
        Assert.Equal(canonicalRelative, created.RelativePath);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("same content", await File.ReadAllTextAsync(sourcePath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissing_UnrelatedSameNamedCandidate_IsNotUsedOrDeleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        ctx.Libraries.Add(lib);
        var mangaA = new Manga { PrimaryTitle = "Manga A", Library = lib };
        var mangaB = new Manga { PrimaryTitle = "Manga B", Library = lib };
        ctx.MangaSeries.Add(mangaA);
        ctx.MangaSeries.Add(mangaB);
        await ctx.SaveChangesAsync(ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Manga A", "Ch1.cbz"),
            Manga = mangaA,
        };
        mangaA.Chapters.Add(chapter);
        await ctx.SaveChangesAsync(ct);

        string otherMangaPath = Path.Combine(temp, "Manga B", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(otherMangaPath)!);
        await File.WriteAllTextAsync(otherMangaPath, "other manga original", ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Manga B", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(otherMangaPath));
        Assert.Equal("other manga original", await File.ReadAllTextAsync(otherMangaPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(Path.Combine("Manga A", "Ch1.cbz"), reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.False(
            await ctx.Chapters.AnyAsync(
                c => c.RelativePath == Path.Combine("Manga B", "Ch1.cbz"),
                ct
            )
        );
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissing_SingleAltTitleCandidate_Repairs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Missing", "Ch1.cbz"),
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string altPath = Path.Combine(temp, "Legacy", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(altPath)!);
        await File.WriteAllTextAsync(altPath, "alt original", ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), altPath, StringComparison.Ordinal)
                        ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                        : new ExtractedMetadata("New Title", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, logger: logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string canonicalPath = Path.Combine(temp, canonicalRelative);
        Assert.False(File.Exists(altPath));
        Assert.True(File.Exists(canonicalPath));
        Assert.Equal("alt original", await File.ReadAllTextAsync(canonicalPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("metadata", StringComparison.OrdinalIgnoreCase)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanInductionUpscaledMoveFails_CreatesOriginalOnlyAndPreservesSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
        };
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(upscaledTemp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        // A regular file where the canonical series directory must be created makes both the
        // service move and the real-move fallback fail deterministically.
        string blockerPath = Path.Combine(upscaledTemp, "New Title");
        await File.WriteAllTextAsync(blockerPath, "blocker", ct);

        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string oldOriginalPath = Path.Combine(temp, oldRelative);
        string oldUpscaledPath = Path.Combine(upscaledTemp, oldRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledPath)!);
        await File.WriteAllTextAsync(oldOriginalPath, "orig content", ct);
        await File.WriteAllTextAsync(oldUpscaledPath, "up content", ct);

        var foundOriginal = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundOriginal }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            Path.Combine(temp, "New Title", "Ch1.cbz"),
            oldUpscaledPath,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string canonicalOriginalPath = Path.Combine(temp, canonicalRelative);
        string canonicalUpscaledPath = Path.Combine(upscaledTemp, canonicalRelative);
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal("orig content", await File.ReadAllTextAsync(canonicalOriginalPath, ct));
        Assert.True(File.Exists(oldUpscaledPath));
        Assert.Equal("up content", await File.ReadAllTextAsync(oldUpscaledPath, ct));
        Assert.False(File.Exists(canonicalUpscaledPath));
        Assert.True(File.Exists(blockerPath));

        var created = await ctx.Chapters.FirstAsync(ct);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.False(created.IsUpscaled);
        Assert.Equal(canonicalRelative, created.RelativePath);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UnreadableCanonicalUpscaleAndDifferingOrphan_PreservesBoth(
        bool chapterMarkedUpscaled,
        bool corrupt
    )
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        string oldDir = Path.Combine(lib.UpscaledLibraryPath!, "Old Dir");
        string oldUpscaledFull = Path.Combine(oldDir, "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaledFull)!);
        Directory.CreateDirectory(oldDir);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(canonicalUpscaledFull, "canonical up", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "stale up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Dir", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalFull,
            canonicalUpscaledFull,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new PageDifferenceResult([], []) { Corrupt = corrupt, ReadFailed = !corrupt });
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), canonicalUpscaledFull, StringComparison.Ordinal)
                        ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                        : new ExtractedMetadata("New Title", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.Equal("canonical up", await File.ReadAllTextAsync(canonicalUpscaledFull, ct));
        Assert.True(File.Exists(oldUpscaledFull));
        Assert.Equal("stale up", await File.ReadAllTextAsync(oldUpscaledFull, ct));
        Assert.True(Directory.Exists(oldDir));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(chapterMarkedUpscaled, reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanScan_UsesFreshDbState_NotStaleTrackedChapter()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        string oldDir = Path.Combine(lib.UpscaledLibraryPath!, "Old Title");
        string oldUpscaledFull = Path.Combine(oldDir, "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaledFull)!);
        Directory.CreateDirectory(oldDir);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(canonicalUpscaledFull, "canonical up", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "canonical up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        // Simulate another actor (e.g. a task) committing the upscaled flag after this context
        // loaded and tracked the chapter.
        await using (ApplicationDbContext updater = _db.CreateContext())
        {
            Chapter persisted = await updater.Chapters.FirstAsync(c => c.Id == chapter.Id, ct);
            persisted.IsUpscaled = true;
            await updater.SaveChangesAsync(ct);
        }

        Assert.False(chapter.IsUpscaled);

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Title", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalFull,
            canonicalUpscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), canonicalUpscaledFull, StringComparison.Ordinal)
                        ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                        : new ExtractedMetadata("New Title", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.False(File.Exists(oldUpscaledFull));
        Assert.False(Directory.Exists(oldDir));
        Assert.True(File.Exists(canonicalUpscaledFull));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        // If the orphan scan reused the stale tracked instance (IsUpscaled=false) it would
        // re-adopt and rewrite metadata a second time; fresh state must keep this at one write.
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                canonicalUpscaledFull,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalRowMissing_RelocatesUpscaledBesideLocatedAlternateOriginal()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string oldOriginalFull = Path.Combine(lib.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, oldRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledFull)!);
        await File.WriteAllTextAsync(oldOriginalFull, "orig", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Missing", "Ch1.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string canonicalOriginalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        StubPagesEqualOnlyFor(
            canonicalOriginalFull,
            oldUpscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.False(File.Exists(oldOriginalFull));
        Assert.False(File.Exists(oldUpscaledFull));
        Assert.True(File.Exists(canonicalOriginalFull));
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.Equal("orig", await File.ReadAllTextAsync(canonicalOriginalFull, ct));
        Assert.Equal("up", await File.ReadAllTextAsync(canonicalUpscaledFull, ct));
        Assert.False(Directory.Exists(Path.Combine(lib.NotUpscaledLibraryPath, "Old Title")));
        Assert.False(Directory.Exists(Path.Combine(lib.UpscaledLibraryPath!, "Old Title")));

        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("nullTask")]
    [InlineData("nullMetadata")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMetadataUnreadable_ReportsInvalidAndPreservesAllArchives(
        string failureMode
    )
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
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string rel = Path.Combine("Series", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        string upscaledFull = Path.Combine(lib.UpscaledLibraryPath!, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(upscaledFull, "up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());

        if (failureMode == "throw")
        {
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns<Task<ExtractedMetadata>>(_ =>
                    throw new InvalidDataException("corrupt archive")
                );
        }
        else if (failureMode == "nullTask")
        {
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns((Task<ExtractedMetadata>)null!);
        }
        else
        {
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult<ExtractedMetadata>(null!));
        }

        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, logger: logger);
        bool libraryChanged = await checker.CheckIntegrity(lib, ct);
        bool chapterChanged = await checker.CheckIntegrity(chapter, ct);

        Assert.True(libraryChanged);
        Assert.True(chapterChanged);
        Assert.True(File.Exists(originalFull));
        Assert.True(File.Exists(upscaledFull));
        Assert.Equal("orig", await File.ReadAllTextAsync(originalFull, ct));
        Assert.Equal("up", await File.ReadAllTextAsync(upscaledFull, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(rel, reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        string expectedWarningFragment = failureMode switch
        {
            "throw" => "Failed to read metadata of original chapter",
            "nullTask" => "Could not read metadata of original chapter",
            _ => "Metadata reader returned no metadata for original chapter",
        };
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(expectedWarningFragment, StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_InductionCanonicalUpscaledTargetInvalid_PreservesBothAndCreatesOriginalOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
        };
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(upscaledTemp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string oldOriginalPath = Path.Combine(temp, oldRelative);
        string oldUpscaledPath = Path.Combine(upscaledTemp, oldRelative);
        string canonicalTargetPath = Path.Combine(upscaledTemp, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalTargetPath)!);
        await File.WriteAllTextAsync(oldOriginalPath, "orig content", ct);
        await File.WriteAllTextAsync(oldUpscaledPath, "valid source up", ct);
        await File.WriteAllTextAsync(canonicalTargetPath, "invalid target up", ct);

        var foundOriginal = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundOriginal }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            Path.Combine(temp, "New Title", "Ch1.cbz"),
            canonicalTargetPath,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        string canonicalOriginalPath = Path.Combine(temp, canonicalRelative);
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal("orig content", await File.ReadAllTextAsync(canonicalOriginalPath, ct));
        Assert.True(File.Exists(oldUpscaledPath));
        Assert.Equal("valid source up", await File.ReadAllTextAsync(oldUpscaledPath, ct));
        Assert.True(File.Exists(canonicalTargetPath));
        Assert.Equal("invalid target up", await File.ReadAllTextAsync(canonicalTargetPath, ct));
        var created = await ctx.Chapters.FirstAsync(ct);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.False(created.IsUpscaled);
        Assert.Equal(canonicalRelative, created.RelativePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_CorruptCanonicalUpscaleWithOldTitleOrphanSource_PreservesBoth(
        bool chapterMarkedUpscaled
    )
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        string oldDir = Path.Combine(lib.UpscaledLibraryPath!, "Old Title");
        string oldUpscaledFull = Path.Combine(oldDir, "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaledFull)!);
        Directory.CreateDirectory(oldDir);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(canonicalUpscaledFull, "corrupt canonical up", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "valid old source up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Title", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalFull,
            canonicalUpscaledFull,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new PageDifferenceResult([], []) { Corrupt = true });
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), canonicalUpscaledFull, StringComparison.Ordinal)
                        ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                        : new ExtractedMetadata("New Title", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(originalFull));
        Assert.Equal("orig", await File.ReadAllTextAsync(originalFull, ct));
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.Equal(
            "corrupt canonical up",
            await File.ReadAllTextAsync(canonicalUpscaledFull, ct)
        );
        Assert.True(File.Exists(oldUpscaledFull));
        Assert.Equal("valid old source up", await File.ReadAllTextAsync(oldUpscaledFull, ct));
        Assert.True(Directory.Exists(oldDir));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(chapterMarkedUpscaled, reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_CatchReanalysisEqualToPages_PreservesAndAdoptsUpscale(
        bool chapterMarkedUpscaled
    )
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
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string rel = Path.Combine("Series", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        string upscaledFull = Path.Combine(lib.UpscaledLibraryPath!, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(upscaledFull, "upscaled content", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            upscaledFull,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new PageDifferenceResult([], []));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.Equal(!chapterMarkedUpscaled, changed);
        Assert.True(File.Exists(upscaledFull));
        Assert.Equal("upscaled content", await File.ReadAllTextAsync(upscaledFull, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_AlternateUpscaleUnverified_LeavesSourceAtOldPathAndDoesNotAdopt()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string oldUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, "Old Title", "Ch1.cbz");
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "relocated but unverified up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            oldUpscaledFull,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.False(changed);
        Assert.True(File.Exists(oldUpscaledFull));
        Assert.Equal(
            "relocated but unverified up",
            await File.ReadAllTextAsync(oldUpscaledFull, ct)
        );
        Assert.True(Directory.Exists(Path.Combine(lib.UpscaledLibraryPath!, "Old Title")));
        Assert.False(File.Exists(canonicalUpscaledFull));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());

        bool secondPassChanged = await checker.CheckIntegrity(chapter, ct);
        Assert.False(secondPassChanged);
        Assert.True(File.Exists(oldUpscaledFull));
        Assert.Equal(
            "relocated but unverified up",
            await File.ReadAllTextAsync(oldUpscaledFull, ct)
        );
        Assert.False(File.Exists(canonicalUpscaledFull));
        var reloadedAfterSecondPass = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.False(reloadedAfterSecondPass.IsUpscaled);
        Assert.Equal(canonicalRelative, reloadedAfterSecondPass.RelativePath);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_InductionCanonicalOnlyUpscaledUnverified_CreatesOriginalOnlyAndPreservesUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
        };
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(upscaledTemp);
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        string rel = Path.Combine("Series", "Ch1.cbz");
        string originalFull = Path.Combine(temp, rel);
        string upscaledFull = Path.Combine(upscaledTemp, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig content", ct);
        await File.WriteAllTextAsync(upscaledFull, "unverified upscaled content", ct);

        var foundChapter = new FoundChapter(
            "Ch1.cbz",
            rel,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundChapter }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundChapter }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalFull,
            upscaledFull,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(originalFull));
        Assert.Equal("orig content", await File.ReadAllTextAsync(originalFull, ct));
        Assert.True(File.Exists(upscaledFull));
        Assert.Equal("unverified upscaled content", await File.ReadAllTextAsync(upscaledFull, ct));
        var created = await ctx.Chapters.FirstAsync(ct);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.False(created.IsUpscaled);
        Assert.Equal(rel, created.RelativePath);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalEmptySeriesMetadata_IsCorrectedAndUpscaledCheckContinues()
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
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string rel = Path.Combine("Series", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        string upscaledFull = Path.Combine(lib.UpscaledLibraryPath!, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(upscaledFull, "up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            upscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        StubStatefulMetadata(path =>
            string.Equals(path, upscaledFull, StringComparison.Ordinal)
                ? new ExtractedMetadata("Series", "Chapter 1", "1")
                : new ExtractedMetadata(string.Empty, "Chapter 1", "1")
        );

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(originalFull));
        Assert.True(File.Exists(upscaledFull));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                originalFull,
                Arg.Is<ExtractedMetadata>(m => m.Series == "Series")
            );
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(upscaledFull, Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanMovedUpscaleUnverified_PreservesCanonicalFileAndKeepsIsUpscaledFalse()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        string oldDir = Path.Combine(lib.UpscaledLibraryPath!, "Old Dir");
        string oldUpscaledFull = Path.Combine(oldDir, "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(oldDir);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "unverified moved up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Dir", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalFull,
            oldUpscaledFull,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.False(changed);
        Assert.True(File.Exists(oldUpscaledFull));
        Assert.Equal("unverified moved up", await File.ReadAllTextAsync(oldUpscaledFull, ct));
        Assert.True(Directory.Exists(oldDir));
        Assert.False(File.Exists(canonicalUpscaledFull));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("could not be verified", StringComparison.Ordinal)
        );

        bool secondPassChanged = await checker.CheckIntegrity(lib, ct);
        Assert.False(secondPassChanged);
        Assert.True(File.Exists(oldUpscaledFull));
        Assert.Equal("unverified moved up", await File.ReadAllTextAsync(oldUpscaledFull, ct));
        Assert.False(File.Exists(canonicalUpscaledFull));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.False(reloaded.IsUpscaled);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_CanonicalOnlyUpscaledUnverifiedForExistingChapter_KeepsIsUpscaledFalse()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(canonicalUpscaledFull, "canonical unverified up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            canonicalRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalFull,
            canonicalUpscaledFull,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new PageDifferenceResult([], []) { ReadFailed = true });
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, logger: logger);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(originalFull));
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.Equal(
            "canonical unverified up",
            await File.ReadAllTextAsync(canonicalUpscaledFull, ct)
        );
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("could not be verified", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_CanonicalTargetIdenticalButUnverified_DoesNotAdoptOrDeleteSource()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        string oldDir = Path.Combine(lib.UpscaledLibraryPath!, "Old Dir");
        string oldUpscaledFull = Path.Combine(oldDir, "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaledFull)!);
        Directory.CreateDirectory(oldDir);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(canonicalUpscaledFull, "identical bytes", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "identical bytes", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Dir", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalFull,
            canonicalUpscaledFull,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new PageDifferenceResult([], []) { ReadFailed = true });
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, logger: logger);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.Equal("identical bytes", await File.ReadAllTextAsync(canonicalUpscaledFull, ct));
        Assert.True(File.Exists(oldUpscaledFull));
        Assert.Equal("identical bytes", await File.ReadAllTextAsync(oldUpscaledFull, ct));
        Assert.True(Directory.Exists(oldDir));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("could not be verified", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_InductionMovedUpscaledUnverified_PreservesMovedFileAndCreatesOriginalOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
        };
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(upscaledTemp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string oldOriginalPath = Path.Combine(temp, oldRelative);
        string oldUpscaledPath = Path.Combine(upscaledTemp, oldRelative);
        string canonicalOriginalPath = Path.Combine(temp, canonicalRelative);
        string canonicalUpscaledPath = Path.Combine(upscaledTemp, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledPath)!);
        await File.WriteAllTextAsync(oldOriginalPath, "orig content", ct);
        await File.WriteAllTextAsync(oldUpscaledPath, "unverified moved up", ct);

        var foundOriginal = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundOriginal }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            canonicalOriginalPath,
            oldUpscaledPath,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal("orig content", await File.ReadAllTextAsync(canonicalOriginalPath, ct));
        Assert.True(File.Exists(oldUpscaledPath));
        Assert.Equal("unverified moved up", await File.ReadAllTextAsync(oldUpscaledPath, ct));
        Assert.True(Directory.Exists(Path.Combine(upscaledTemp, "Old Title")));
        Assert.False(File.Exists(canonicalUpscaledPath));
        var created = await ctx.Chapters.FirstAsync(ct);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.False(created.IsUpscaled);
        Assert.Equal(canonicalRelative, created.RelativePath);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());

        await checker.CheckIntegrity(lib, ct);
        Assert.True(File.Exists(oldUpscaledPath));
        Assert.Equal("unverified moved up", await File.ReadAllTextAsync(oldUpscaledPath, ct));
        Assert.False(File.Exists(canonicalUpscaledPath));
        Assert.True(File.Exists(canonicalOriginalPath));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == created.Id, ct);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_InductionCanonicalUpscaledTargetIdenticalButUnverified_CreatesOriginalOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
        };
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(upscaledTemp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string oldOriginalPath = Path.Combine(temp, oldRelative);
        string oldUpscaledPath = Path.Combine(upscaledTemp, oldRelative);
        string canonicalTargetPath = Path.Combine(upscaledTemp, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalTargetPath)!);
        await File.WriteAllTextAsync(oldOriginalPath, "orig content", ct);
        await File.WriteAllTextAsync(oldUpscaledPath, "identical up bytes", ct);
        await File.WriteAllTextAsync(canonicalTargetPath, "identical up bytes", ct);

        var foundOriginal = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundOriginal }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            Path.Combine(temp, canonicalRelative),
            canonicalTargetPath,
            resultForExpectedPair: false,
            resultForOtherPairs: true
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(oldUpscaledPath));
        Assert.Equal("identical up bytes", await File.ReadAllTextAsync(oldUpscaledPath, ct));
        Assert.True(File.Exists(canonicalTargetPath));
        Assert.Equal("identical up bytes", await File.ReadAllTextAsync(canonicalTargetPath, ct));
        var created = await ctx.Chapters.FirstAsync(ct);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.False(created.IsUpscaled);
        Assert.Equal(canonicalRelative, created.RelativePath);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissing_DuplicateDeletionRefused_PreservesBothAndDoesNotClaimSuccess()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "POSIX directory permissions are required to refuse the duplicate deletion."
        );
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string sourceDirectory = Path.Combine(temp, "Old Title");
        string targetDirectory = Path.Combine(temp, "New Title");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(targetDirectory);

        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Missing", "Ch1.cbz"),
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string sourceRelative = Path.Combine("Old Title", "Ch1.cbz");
        string sourcePath = Path.Combine(temp, sourceRelative);
        string targetPath = Path.Combine(temp, "New Title", "Ch1.cbz");
        await File.WriteAllTextAsync(sourcePath, "identical original bytes", ct);
        await File.WriteAllTextAsync(targetPath, "identical original bytes", ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
            {
                string path = NormalizePath(ci.Arg<string>());
                return Task.FromResult(
                    string.Equals(path, NormalizePath(targetPath), StringComparison.Ordinal)
                        ? new ExtractedMetadata("Other Series", "Chapter 1", "1")
                        : new ExtractedMetadata("New Title", "Chapter 1", "1")
                );
            });
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        UnixFileMode originalMode = UnixFileMode.None;
        if (!OperatingSystem.IsWindows())
        {
            originalMode = File.GetUnixFileMode(sourceDirectory);
            File.SetUnixFileMode(
                sourceDirectory,
                UnixFileMode.UserRead
                    | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead
                    | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead
                    | UnixFileMode.OtherExecute
            );
        }

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                string probePath = Path.Combine(sourceDirectory, $".probe-{Guid.NewGuid():N}.tmp");
                bool couldWriteProbe = false;
                try
                {
                    await File.WriteAllTextAsync(probePath, string.Empty, ct);
                    couldWriteProbe = true;
                    File.Delete(probePath);
                }
                catch
                {
                    try
                    {
                        if (File.Exists(probePath))
                        {
                            File.Delete(probePath);
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup of the permission probe.
                    }
                }

                Assert.SkipWhen(
                    couldWriteProbe,
                    "This account can still write into a read-only directory (for example when running as root); the duplicate-deletion refusal path cannot be exercised."
                );
            }

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            Assert.True(File.Exists(sourcePath));
            Assert.Equal("identical original bytes", await File.ReadAllTextAsync(sourcePath, ct));
            Assert.True(File.Exists(targetPath));
            Assert.Equal("identical original bytes", await File.ReadAllTextAsync(targetPath, ct));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(sourceRelative, reloaded.RelativePath);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Could not delete duplicate original file",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Level == LogLevel.Information
                && entry.Message.Contains(
                    "Deleted duplicate original file",
                    StringComparison.Ordinal
                )
            );
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(sourceDirectory, originalMode);
            }

            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissingDifferingCanonicalTarget_RowKeepsVerifiedSourceAndPreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
        };
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(upscaledTemp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Missing", "Ch1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string misplacedUpscaledFull = Path.Combine(temp, canonicalRelative);
        string verifiedOriginalFull = Path.Combine(temp, "Old Title", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(misplacedUpscaledFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(verifiedOriginalFull)!);
        await File.WriteAllTextAsync(misplacedUpscaledFull, "upscaled misplaced", ct);
        await File.WriteAllTextAsync(verifiedOriginalFull, "verified original", ct);

        var foundMisplacedUpscaled = new FoundChapter(
            "Ch1.cbz",
            canonicalRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundMisplacedUpscaled }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(misplacedUpscaledFull, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<UpscalerProfileJsonDto?>(
                    new UpscalerProfileJsonDto
                    {
                        Name = "P",
                        UpscalerMethod = UpscalerMethod.MangaJaNai,
                        ScalingFactor = 2,
                        CompressionFormat = CompressionFormat.Avif,
                        Quality = 50,
                    }
                )
            );
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(misplacedUpscaledFull));
        Assert.Equal("upscaled misplaced", await File.ReadAllTextAsync(misplacedUpscaledFull, ct));
        Assert.True(File.Exists(verifiedOriginalFull));
        Assert.Equal("verified original", await File.ReadAllTextAsync(verifiedOriginalFull, ct));
        Assert.False(File.Exists(Path.Combine(upscaledTemp, "New Title", "Ch1.cbz")));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        // The canonical-path archive is conservatively treated as an original candidate as well,
        // so with two differing candidates the row is left untouched instead of picking one.
        Assert.Equal(Path.Combine("Missing", "Ch1.cbz"), reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("are ambiguous", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanMissingOriginal_RowNotReboundToUnoccupiedCanonicalPath()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string oldRowRelative = Path.Combine("Old Row", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRowRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string verifiedSourceFull = Path.Combine(
            lib.NotUpscaledLibraryPath,
            "Old Title",
            "Ch1.cbz"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(verifiedSourceFull)!);
        await File.WriteAllTextAsync(verifiedSourceFull, "verified source orig", ct);
        // Block the canonical original target with a directory so relocation fails.
        Directory.CreateDirectory(Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative));

        string upscaledFull = Path.Combine(lib.UpscaledLibraryPath!, oldRowRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFull)!);
        await File.WriteAllTextAsync(upscaledFull, "orphan upscaled", ct);

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            oldRowRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.False(changed);
        Assert.True(File.Exists(verifiedSourceFull));
        Assert.Equal("verified source orig", await File.ReadAllTextAsync(verifiedSourceFull, ct));
        Assert.True(File.Exists(upscaledFull));
        Assert.Equal("orphan upscaled", await File.ReadAllTextAsync(upscaledFull, ct));
        Assert.False(File.Exists(Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative)));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(oldRowRelative, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_InductionVerifiedCanonicalUpscaledTargetWithDifferingOldSource_AdoptsCanonicalAndPreservesSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string upscaledTemp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = temp,
            UpscaledLibraryPath = upscaledTemp,
        };
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(upscaledTemp);
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string oldOriginalPath = Path.Combine(temp, oldRelative);
        string oldUpscaledPath = Path.Combine(upscaledTemp, oldRelative);
        string canonicalOriginalPath = Path.Combine(temp, canonicalRelative);
        string canonicalUpscaledPath = Path.Combine(upscaledTemp, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaledPath)!);
        await File.WriteAllTextAsync(oldOriginalPath, "orig content", ct);
        await File.WriteAllTextAsync(oldUpscaledPath, "old source up", ct);
        await File.WriteAllTextAsync(canonicalUpscaledPath, "valid canonical up", ct);

        var foundOriginal = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            oldRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(temp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundOriginal }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            canonicalOriginalPath,
            canonicalUpscaledPath,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        StubStatefulMetadata(_ => new ExtractedMetadata("Old Title", "Chapter 1", "1"));

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal("orig content", await File.ReadAllTextAsync(canonicalOriginalPath, ct));
        Assert.False(File.Exists(oldOriginalPath));
        Assert.True(File.Exists(canonicalUpscaledPath));
        Assert.Equal("valid canonical up", await File.ReadAllTextAsync(canonicalUpscaledPath, ct));
        Assert.True(File.Exists(oldUpscaledPath));
        Assert.Equal("old source up", await File.ReadAllTextAsync(oldUpscaledPath, ct));
        Assert.True(Directory.Exists(Path.Combine(upscaledTemp, "Old Title")));
        var created = await ctx.Chapters.FirstAsync(ct);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.True(created.IsUpscaled);
        Assert.Equal(canonicalRelative, created.RelativePath);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                canonicalOriginalPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                canonicalUpscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_CanonicalOriginalDiffersWhileOldOriginalExists_RowStaysOldAndNoUpscaleDeleted(
        bool chapterMarkedUpscaled
    )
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string oldOriginal = Path.Combine(lib.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(lib.UpscaledLibraryPath!, oldRelative);
        string canonicalOriginal = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaled = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaled)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalOriginal)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaled)!);
        await File.WriteAllTextAsync(oldOriginal, "old original", ct);
        await File.WriteAllTextAsync(oldUpscaled, "old upscaled", ct);
        await File.WriteAllTextAsync(canonicalOriginal, "canonical differing original", ct);
        await File.WriteAllTextAsync(canonicalUpscaled, "canonical upscaled", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRelative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        StubPagesEqualOnlyFor(
            oldOriginal,
            oldUpscaled,
            resultForExpectedPair: false,
            resultForOtherPairs: false
        );
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new PageDifferenceResult([], []) { ReadFailed = true });
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.Equal("old original", await File.ReadAllTextAsync(oldOriginal, ct));
        Assert.Equal("old upscaled", await File.ReadAllTextAsync(oldUpscaled, ct));
        Assert.Equal(
            "canonical differing original",
            await File.ReadAllTextAsync(canonicalOriginal, ct)
        );
        Assert.Equal("canonical upscaled", await File.ReadAllTextAsync(canonicalUpscaled, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(oldRelative, reloaded.RelativePath);
        Assert.Equal(chapterMarkedUpscaled, reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Theory]
    [InlineData(false, "absent")]
    [InlineData(true, "absent")]
    [InlineData(false, "differing")]
    [InlineData(true, "differing")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_AlternateUpscaleWithUnsafeCanonicalOriginal_LeavesRowOldAndSourceUntouched(
        bool chapterMarkedUpscaled,
        string canonicalOriginalMode
    )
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string oldOriginal = Path.Combine(lib.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(lib.UpscaledLibraryPath!, oldRelative);
        string canonicalOriginal = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaled = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaled)!);
        await File.WriteAllTextAsync(oldOriginal, "old original", ct);
        await File.WriteAllTextAsync(oldUpscaled, "old upscale", ct);

        if (canonicalOriginalMode == "absent")
        {
            Directory.CreateDirectory(canonicalOriginal);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(canonicalOriginal)!);
            await File.WriteAllTextAsync(canonicalOriginal, "differing canonical original", ct);
        }

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRelative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            oldOriginal,
            oldUpscaled,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.False(changed);
        Assert.True(File.Exists(oldOriginal));
        Assert.Equal("old original", await File.ReadAllTextAsync(oldOriginal, ct));
        Assert.True(File.Exists(oldUpscaled));
        Assert.Equal("old upscale", await File.ReadAllTextAsync(oldUpscaled, ct));
        Assert.False(File.Exists(canonicalUpscaled));
        if (canonicalOriginalMode == "differing")
        {
            Assert.True(File.Exists(canonicalOriginal));
            Assert.Equal(
                "differing canonical original",
                await File.ReadAllTextAsync(canonicalOriginal, ct)
            );
        }
        else
        {
            Assert.False(File.Exists(canonicalOriginal));
        }

        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("Cannot adopt alternate upscale", StringComparison.Ordinal)
        );

        bool secondPassChanged = await checker.CheckIntegrity(chapter, ct);
        Assert.False(secondPassChanged);
        Assert.True(File.Exists(oldOriginal));
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(canonicalUpscaled));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(oldRelative, reloaded.RelativePath);
        Assert.Equal(chapterMarkedUpscaled, reloaded.IsUpscaled);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_IdenticalCanonicalOriginal_RelocatesUpscaleAndRebindsCanonical()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string oldOriginal = Path.Combine(lib.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(lib.UpscaledLibraryPath!, oldRelative);
        string canonicalOriginal = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaled = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaled)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalOriginal)!);
        await File.WriteAllTextAsync(oldOriginal, "same original", ct);
        await File.WriteAllTextAsync(canonicalOriginal, "same original", ct);
        await File.WriteAllTextAsync(oldUpscaled, "upscale content", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            canonicalOriginal,
            canonicalUpscaled,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.False(File.Exists(oldOriginal));
        Assert.True(File.Exists(canonicalOriginal));
        Assert.Equal("same original", await File.ReadAllTextAsync(canonicalOriginal, ct));
        Assert.False(File.Exists(oldUpscaled));
        Assert.True(File.Exists(canonicalUpscaled));
        Assert.Equal("upscale content", await File.ReadAllTextAsync(canonicalUpscaled, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EnsureChapterPathMatchesCanonicalAsync_RootPolicyRefusal_PreservesRowPathAndDoesNotAcquireEpoch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
            string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
            string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
            string oldOriginal = Path.Combine(notRoot, oldRelative);
            string canonicalOriginal = Path.Combine(notRoot, canonicalRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
            Directory.CreateDirectory(Path.GetDirectoryName(canonicalOriginal)!);
            await File.WriteAllTextAsync(oldOriginal, "same original", ct);
            await File.WriteAllTextAsync(canonicalOriginal, "same original", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = oldRelative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            // Make the mutation-time root policy refuse: the upscaled root is missing even though
            // the identical old/canonical originals would otherwise allow the rebind.
            Directory.Delete(upscaledRoot);
            long versionBefore = MutationGateTestSupport.Version([notRoot, upscaledRoot]);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            await checker.EnsureChapterPathMatchesCanonicalAsync(
                ctx,
                lib,
                chapter,
                canonicalRelative,
                null,
                ct
            );

            Assert.Equal(oldRelative, chapter.RelativePath);
            Assert.Equal(0, checker.MutationEpochCreateCount);
            Assert.Equal(versionBefore, MutationGateTestSupport.Version([notRoot, upscaledRoot]));
            Assert.True(File.Exists(oldOriginal));
            Assert.True(File.Exists(canonicalOriginal));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing canonical original path rebind",
                    StringComparison.Ordinal
                )
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_EnsureCanonicalPath_NeitherOriginalExists_RowStaysOld(
        bool chapterMarkedUpscaled
    )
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Legacy", Manga = manga });
        string oldRowRelative = Path.Combine("Old Row", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string canonicalOriginal = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaled = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaled)!);
        // Block canonical original relocation with a directory so no original lands there.
        Directory.CreateDirectory(canonicalOriginal);
        await File.WriteAllTextAsync(canonicalUpscaled, "canonical up", ct);
        string sourceOriginal = Path.Combine(lib.NotUpscaledLibraryPath, "Legacy", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceOriginal)!);
        await File.WriteAllTextAsync(sourceOriginal, "source elsewhere", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRowRelative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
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
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.Equal(chapterMarkedUpscaled, changed);
        Assert.True(File.Exists(sourceOriginal));
        Assert.Equal("source elsewhere", await File.ReadAllTextAsync(sourceOriginal, ct));
        Assert.False(File.Exists(canonicalOriginal));
        Assert.True(File.Exists(canonicalUpscaled));
        Assert.Equal("canonical up", await File.ReadAllTextAsync(canonicalUpscaled, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(oldRowRelative, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OldTitleUpscaleNotInOtherTitles_LeavesUntouchedAsUnverifiedOwnership()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string oldUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, "Old Title", "Ch1.cbz");
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "old title up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            oldUpscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), originalFull, StringComparison.Ordinal)
                        ? new ExtractedMetadata("New Title", "Chapter 1", "1")
                        : new ExtractedMetadata("Old Title", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(chapter, ct);

        // The old-title directory is not in OtherTitles and the candidate's metadata identifies
        // "Old Title", which is not a title of this manga. Ownership is unknown, so the file must
        // be left untouched and never adopted or moved.
        Assert.True(changed);
        Assert.True(File.Exists(oldUpscaledFull));
        Assert.Equal("old title up", await File.ReadAllTextAsync(oldUpscaledFull, ct));
        Assert.True(Directory.Exists(Path.Combine(lib.UpscaledLibraryPath!, "Old Title")));
        Assert.False(File.Exists(canonicalUpscaledFull));
        Assert.True(File.Exists(originalFull));
        Assert.Equal("orig", await File.ReadAllTextAsync(originalFull, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OldTitleUpscaleWithMatchingMetadataOwner_RelocatedAndAdopted()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string oldUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, "Old Title", "Ch1.cbz");
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "old title up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            oldUpscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), canonicalUpscaledFull, StringComparison.Ordinal)
                        ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                        : new ExtractedMetadata("New Title", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.False(File.Exists(oldUpscaledFull));
        Assert.False(Directory.Exists(Path.Combine(lib.UpscaledLibraryPath!, "Old Title")));
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.Equal("old title up", await File.ReadAllTextAsync(canonicalUpscaledFull, ct));
        Assert.True(File.Exists(originalFull));
        Assert.Equal("orig", await File.ReadAllTextAsync(originalFull, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                canonicalUpscaledFull,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_MultipleOldTitleUpscalesAmbiguous_LeavesUntouched(
        bool chapterMarkedUpscaled
    )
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string firstOldFull = Path.Combine(lib.UpscaledLibraryPath!, "First Old", "Ch1.cbz");
        string secondOldFull = Path.Combine(lib.UpscaledLibraryPath!, "Second Old", "Ch1.cbz");
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(firstOldFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(secondOldFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(firstOldFull, "first old up", ct);
        await File.WriteAllTextAsync(secondOldFull, "second old up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(
                        NormalizePath(ci.ArgAt<string>(0)),
                        NormalizePath(originalFull),
                        StringComparison.Ordinal
                    )
                )
            );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.Equal(chapterMarkedUpscaled, changed);
        Assert.True(File.Exists(firstOldFull));
        Assert.Equal("first old up", await File.ReadAllTextAsync(firstOldFull, ct));
        Assert.True(File.Exists(secondOldFull));
        Assert.Equal("second old up", await File.ReadAllTextAsync(secondOldFull, ct));
        Assert.True(Directory.Exists(Path.Combine(lib.UpscaledLibraryPath!, "First Old")));
        Assert.True(Directory.Exists(Path.Combine(lib.UpscaledLibraryPath!, "Second Old")));
        Assert.False(File.Exists(canonicalUpscaledFull));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.Equal(chapterMarkedUpscaled, reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        if (chapterMarkedUpscaled)
        {
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Found multiple possible upscaled archives",
                    StringComparison.Ordinal
                )
            );
        }
        else
        {
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Found multiple possible upscaled archives",
                    StringComparison.Ordinal
                )
            );
        }
    }

    [Theory]
    [InlineData(false, "Other Series", "Other Series")]
    [InlineData(true, "Other Series", "Other Series")]
    [InlineData(true, "Other Series", "New Title")]
    [InlineData(true, "Unknown Dir", "Other Series")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_RecursiveFallbackDoesNotStealOtherMangasSameNamedUpscale(
        bool chapterMarkedUpscaled,
        string candidateDirectory,
        string candidateMetadataSeries
    )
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        var otherManga = new Manga { PrimaryTitle = "Other Series", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        string otherUpscaleFull = Path.Combine(
            lib.UpscaledLibraryPath!,
            candidateDirectory,
            "Ch1.cbz"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(otherUpscaleFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(otherUpscaleFull, "other series up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        lib.MangaSeries.Add(otherManga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(
                        NormalizePath(ci.ArgAt<string>(0)),
                        NormalizePath(originalFull),
                        StringComparison.Ordinal
                    )
                        && string.Equals(
                            NormalizePath(ci.ArgAt<string>(1)),
                            NormalizePath(otherUpscaleFull),
                            StringComparison.Ordinal
                        )
                )
            );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(
                        NormalizePath(ci.Arg<string>()),
                        NormalizePath(otherUpscaleFull),
                        StringComparison.Ordinal
                    )
                        ? new ExtractedMetadata(candidateMetadataSeries, "Chapter 1", "1")
                        : new ExtractedMetadata("New Title", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.Equal(chapterMarkedUpscaled, changed);
        Assert.True(File.Exists(otherUpscaleFull));
        Assert.Equal("other series up", await File.ReadAllTextAsync(otherUpscaleFull, ct));
        Assert.True(Directory.Exists(Path.GetDirectoryName(otherUpscaleFull)!));
        Assert.False(File.Exists(canonicalUpscaledFull));
        Assert.True(File.Exists(originalFull));
        Assert.Equal("orig", await File.ReadAllTextAsync(originalFull, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ExistingUpscaleTask_Processing_CanonicalUpToDate_AdoptsInsteadOfMaybeInProgress()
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

        string rel = Path.Combine("Series", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        string upscaledFull = Path.Combine(lib.UpscaledLibraryPath!, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(upscaledFull, "up", ct);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        var profile = new UpscalerProfile
        {
            Name = "P",
            CompressionFormat = CompressionFormat.Avif,
            Quality = 50,
            ScalingFactor = ScaleFactor.TwoX,
        };
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var processingTask = new PersistedTask
        {
            Data = new UpscaleTask(chapter, profile),
            Order = 1,
            Status = PersistedTaskStatus.Processing,
        };
        ctx.PersistedTasks.Add(processingTask);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            upscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));

        var checker = CreateChecker(ctx);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        var task = await ctx
            .PersistedTasks.AsNoTracking()
            .FirstAsync(t => t.Id == processingTask.Id, ct);
        Assert.Equal(PersistedTaskStatus.Processing, task.Status);
        Assert.Equal(1, task.Order);
#pragma warning disable xUnit1051
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<UpscaleTask>());
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
#pragma warning restore xUnit1051
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ChapterOriginalPathWithUpscalerJson_RepeatedScanPreservesFileAndRow(
        bool chapterMarkedUpscaled
    )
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

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string rel = Path.Combine("Series", "Ch1.cbz");
        string originalPath = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        string upscaledPath = Path.Combine(lib.UpscaledLibraryPath!, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "only original", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var found = new FoundChapter(
            "Ch1.cbz",
            rel,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(new[] { found }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(originalPath, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<UpscalerProfileJsonDto?>(
                    new UpscalerProfileJsonDto
                    {
                        Name = "P",
                        UpscalerMethod = UpscalerMethod.MangaJaNai,
                        ScalingFactor = 2,
                        CompressionFormat = CompressionFormat.Avif,
                        Quality = 50,
                    }
                )
            );
        // Page equality must never be able to authorize comparing an archive with itself.
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(true));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

        bool firstPassChanged = await checker.CheckIntegrity(lib, ct);
        bool secondPassChanged = await checker.CheckIntegrity(lib, ct);

        Assert.Equal(chapterMarkedUpscaled, firstPassChanged);
        Assert.False(secondPassChanged);
        Assert.True(File.Exists(originalPath));
        Assert.Equal("only original", await File.ReadAllTextAsync(originalPath, ct));
        Assert.False(File.Exists(upscaledPath));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(rel, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains(
                "detected as upscaled; treating conservatively as the chapter's original",
                StringComparison.Ordinal
            )
        );
        await _upscalerJsonHandling
            .DidNotReceive()
            .ReadUpscalerJsonAsync(originalPath, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ChapterRelativePathContainsUpscaled_RepeatedScanPreservesOriginalUnderOriginalRoot(
        bool chapterMarkedUpscaled
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string oldRel = Path.Combine("Series", "_upscaled", "Ch1.cbz");
        string canonicalRel = Path.Combine("Series", "Ch1.cbz");
        string oldOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, oldRel);
        string canonicalOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRel);
        string canonicalUpscaledPath = Path.Combine(lib.UpscaledLibraryPath!, canonicalRel);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
        await File.WriteAllTextAsync(oldOriginalPath, "only original", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRel,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var found = new FoundChapter(
            "Ch1.cbz",
            oldRel,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(new[] { found }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));
        StubPagesEqualOnlyFor(
            canonicalOriginalPath,
            canonicalUpscaledPath,
            resultForExpectedPair: false,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool firstPassChanged = await checker.CheckIntegrity(lib, ct);
        bool secondPassChanged = await checker.CheckIntegrity(lib, ct);

        Assert.True(firstPassChanged);
        Assert.False(secondPassChanged);
        Assert.False(File.Exists(oldOriginalPath));
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal("only original", await File.ReadAllTextAsync(canonicalOriginalPath, ct));
        Assert.False(File.Exists(canonicalUpscaledPath));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRel, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalOldTitlePathWithUpscalerJson_CanonicalizesInsideOriginalRootAndPreservesRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);

        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string oldRel = Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRel = Path.Combine("New Title", "Ch1.cbz");
        string oldOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, oldRel);
        string canonicalOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRel);
        string canonicalUpscaledPath = Path.Combine(lib.UpscaledLibraryPath!, canonicalRel);
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
        await File.WriteAllTextAsync(oldOriginalPath, "only original", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = oldRel,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var found = new FoundChapter(
            "Ch1.cbz",
            oldRel,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("New Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(new[] { found }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(oldOriginalPath, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<UpscalerProfileJsonDto?>(
                    new UpscalerProfileJsonDto
                    {
                        Name = "P",
                        UpscalerMethod = UpscalerMethod.MangaJaNai,
                        ScalingFactor = 2,
                        CompressionFormat = CompressionFormat.Avif,
                        Quality = 50,
                    }
                )
            );
        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(true));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool firstPassChanged = await checker.CheckIntegrity(lib, ct);
        bool secondPassChanged = await checker.CheckIntegrity(lib, ct);

        Assert.True(firstPassChanged);
        Assert.False(secondPassChanged);
        Assert.False(File.Exists(oldOriginalPath));
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal("only original", await File.ReadAllTextAsync(canonicalOriginalPath, ct));
        Assert.False(File.Exists(canonicalUpscaledPath));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRel, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_EqualPageNamesDifferentBytes_StaleDuplicateDeletedAfterStrongVerification(
        bool keepUnrelatedFileInOldDirectory
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true,
            includeUnrelatedFileInOldDirectory: keepUnrelatedFileInOldDirectory
        );
        byte[] originalBytes = await File.ReadAllBytesAsync(layout.OriginalPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        string unrelatedPath = Path.Combine(layout.OldTitleDirectory, "keep.txt");

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );

        bool changed = await checker.CheckIntegrity(layout.Library, ct);

        Assert.True(changed);
        Assert.False(File.Exists(layout.OrphanPath));
        Assert.True(File.Exists(layout.OriginalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(layout.OriginalPath, ct));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        if (keepUnrelatedFileInOldDirectory)
        {
            Assert.True(Directory.Exists(layout.OldTitleDirectory));
            Assert.True(File.Exists(unrelatedPath));
        }
        else
        {
            Assert.False(Directory.Exists(layout.OldTitleDirectory));
        }

        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == layout.Chapter.Id, ct);
        Assert.Equal(layout.CanonicalRelative, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.True(
            HasLogEntry(
                logger,
                LogLevel.Information,
                "Deleted superseded upscaled orphan file",
                "passed strong verification",
                "differing metadata/zip bytes no longer block deletion"
            ),
            "Expected the semantic superseded-delete success log."
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("byte-identical", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_EqualPageNamesDifferentBytes_AdoptionScanPreservesSourceThenNextScanSemanticallyDeletes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: false
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );

        bool firstChanged = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.True(firstChanged);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.True(Directory.Exists(layout.OldTitleDirectory));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        var afterAdoption = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == layout.Chapter.Id, ct);
        Assert.True(afterAdoption.IsUpscaled);
        Assert.Equal(layout.CanonicalRelative, afterAdoption.RelativePath);
        Assert.True(
            HasLogEntry(
                logger,
                LogLevel.Warning,
                "Preserving upscaled source",
                "because the files are not byte-identical"
            )
        );

        bool secondChanged = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.True(secondChanged);
        Assert.False(File.Exists(layout.OrphanPath));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.False(Directory.Exists(layout.OldTitleDirectory));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.True(
            HasLogEntry(
                logger,
                LogLevel.Information,
                "Deleted superseded upscaled orphan file",
                "passed strong verification"
            )
        );
        var afterCleanup = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == layout.Chapter.Id, ct);
        Assert.True(afterCleanup.IsUpscaled);
        Assert.Equal(layout.CanonicalRelative, afterCleanup.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
    }

    [Theory]
    [InlineData("corrupt", "the target archive metadata could not be read")]
    [InlineData("missingComicInfo", "the target archive has no ComicInfo.xml metadata")]
    [InlineData("unownedSeries", "series 'Unrelated Series' is empty or not owned by this manga")]
    [InlineData("titleMismatch", "does not match expected chapter title 'Chapter 1'")]
    [InlineData("numberMismatch", "does not match expected number '1'")]
    [InlineData("pageStemsMismatch", "page stems do not match the original archive's page stems")]
    [InlineData("duplicatePageStem", "archive contains duplicate page stem '001'")]
    [InlineData("invalidPageStem", "has an empty or invalid page stem")]
    [InlineData(
        "zeroLengthPages",
        "the target archive has unusable pages: page entry '001.png' is empty"
    )]
    [InlineData(
        "zeroLengthPageBesideValid",
        "the target archive has unusable pages: page entry '002.png' is empty"
    )]
    [InlineData(
        "corruptPageBesideValid",
        "the target archive has unusable pages: page entry '002.png' does not have a recognized image header"
    )]
    [InlineData(
        "truncatedHeaderBesideValid",
        "the target archive has unusable pages: page entry '002.png' does not have a recognized image header"
    )]
    [InlineData(
        "headerOnlyPng",
        "the target archive has unusable pages: page entry '002.png' is not a structurally valid PNG image: missing IEND chunk"
    )]
    [InlineData(
        "headerOnlyJpeg",
        "the target archive has unusable pages: page entry '002.jpg' is not a structurally valid JPEG image: missing EOI marker before end of entry"
    )]
    [InlineData(
        "headerOnlyBmp",
        "the target archive has unusable pages: page entry '002.bmp' is not a structurally valid BMP image: BMP header is truncated"
    )]
    [InlineData(
        "headerOnlyWebp",
        "the target archive has unusable pages: page entry '002.webp' is not a structurally valid WebP image: WebP entry contains no chunks"
    )]
    [InlineData(
        "headerOnlyAvif",
        "the target archive has unusable pages: page entry '002.avif' is not a structurally valid AVIF image: AVIF entry has no meta box"
    )]
    [InlineData(
        "truncatedMidPayload",
        "the target archive has unusable pages: page entry '002.png' is not a structurally valid PNG image: chunk 'IEND' extends past the end of the entry"
    )]
    [InlineData(
        "crcMismatchTarget",
        "the target archive has unusable pages: page entry '001.png' failed its CRC32 integrity check"
    )]
    [InlineData(
        "onlyNonImageEntries",
        "the target archive page structure is invalid: archive contains no supported image pages"
    )]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_TargetVerificationFailure_PreservesBoth(
        string failureCase,
        string expectedReason
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        WriteSupersededTargetVerificationFailure(layout, failureCase);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([layout.UpscaledRoot]));
        Assert.True(
            HasWarningStartingWith(logger, "Preserving both upscaled archives", expectedReason),
            $"Expected a preservation warning with '{expectedReason}'. Warnings: {string.Join(" | ", logger.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message))}"
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("byte-identical", StringComparison.Ordinal)
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == layout.Chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(layout.CanonicalRelative, reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
    }

    [Theory]
    [InlineData("missing", "upscaler.json entry is missing")]
    [InlineData("malformed", "upscaler.json could not be parsed as a valid profile")]
    [InlineData("invalidMethod", "upscaler.json has an undefined UpscalerMethod")]
    [InlineData("invalidScaling", "upscaler.json has a non-positive ScalingFactor")]
    [InlineData("invalidCompression", "upscaler.json has an undefined CompressionFormat")]
    [InlineData("negativeQuality", "upscaler.json has a negative Quality")]
    [InlineData("emptyName", "upscaler.json has an empty Name")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_UpscalerMarkerFailure_PreservesBoth(
        string failureCase,
        string expectedReason
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        WriteSupersededTargetMarkerFailure(layout, failureCase);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([layout.UpscaledRoot]));
        Assert.True(
            HasWarningStartingWith(logger, "Preserving both upscaled archives", expectedReason),
            $"Expected a preservation warning with '{expectedReason}'."
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("byte-identical", StringComparison.Ordinal)
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
    }

    [Theory]
    [InlineData("missing", "upscaler.json entry is missing")]
    [InlineData("malformed", "upscaler.json could not be parsed as a valid profile")]
    [InlineData("invalidMethod", "upscaler.json has an undefined UpscalerMethod")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_MarkerAndCorruptPage_MarkerReasonWins_PreservesBoth(
        string failureCase,
        string expectedMarkerReason
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        WriteSupersededTargetMarkerAndCorruptPageFailure(layout, failureCase);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([layout.UpscaledRoot]));
        Assert.True(
            HasWarningStartingWith(
                logger,
                "Preserving both upscaled archives",
                expectedMarkerReason
            ),
            $"Expected the upscaler marker failure '{expectedMarkerReason}' to win."
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && (
                entry.Message.Contains("unusable pages", StringComparison.Ordinal)
                || entry.Message.Contains("structurally valid", StringComparison.Ordinal)
                || entry.Message.Contains("byte-identical", StringComparison.Ordinal)
            )
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
    }

    [Theory]
    [InlineData("corrupt", "the original archive metadata could not be read")]
    [InlineData("missingComicInfo", "the original archive has no ComicInfo.xml metadata")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_OriginalMetadataFailure_PreservesBoth(
        string failureCase,
        string expectedReason
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        if (failureCase == "corrupt")
        {
            File.WriteAllBytes(layout.OriginalPath, "definitely not a zip archive"u8.ToArray());
        }
        else
        {
            byte[] p1 = SupersededPngPage(1);
            byte[] p2 = SupersededPngPage(2);
            CreateCbz(layout.OriginalPath, ("001.png", p1), ("002.png", p2));
        }
        byte[] originalBytes = await File.ReadAllBytesAsync(layout.OriginalPath, ct);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(layout.OriginalPath, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.True(
            HasWarningStartingWith(logger, "Preserving both upscaled archives", expectedReason),
            $"Expected a preservation warning with '{expectedReason}'."
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("byte-identical", StringComparison.Ordinal)
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_AmbiguousMangaAssociation_PreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true,
            addSecondMangaWithOldTitle: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([layout.UpscaledRoot]));
        Assert.True(
            HasLogEntry(
                logger,
                LogLevel.Warning,
                "matches multiple manga series",
                "Leaving everything untouched"
            )
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_NonUniqueFileNameMatch_PreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true,
            orphanRelativePath: Path.Combine("New Title", "_upscaled", "Ch1.cbz"),
            addSecondChapterWithSameFileName: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([layout.UpscaledRoot]));
        Assert.True(
            HasWarningStartingWith(
                logger,
                "Preserving both upscaled archives",
                "filename match is not unique"
            )
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
        Assert.Equal(2, await ctx.Chapters.CountAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_UnconfidentAssociation_PreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "New Title", Library = library };
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
            string chapterRelative = Path.Combine("Custom", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, chapterRelative);
            string otherCanonicalOriginal = Path.Combine(notRoot, "New Title", "Ch1.cbz");
            string canonicalUpscaledPath = Path.Combine(upscaledRoot, chapterRelative);
            string orphanRelative = Path.Combine("Custom", "_upscaled", "Ch1.cbz");
            string orphanPath = Path.Combine(upscaledRoot, orphanRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(otherCanonicalOriginal)!);
            Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaledPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(orphanPath)!);
            WriteSupersededCanonicalOriginalArchive(originalPath);
            WriteSupersededCanonicalOriginalArchive(otherCanonicalOriginal, "Different Series");
            WriteSupersededCanonicalTargetArchive(canonicalUpscaledPath);
            byte[] orphanBytes = WriteSupersededOldTitleOrphanArchiveAndRead(
                orphanPath,
                "Stale Series"
            );

            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = chapterRelative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            var foundOrphan = new FoundChapter(
                "Ch1.cbz",
                orphanRelative,
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Stale Series", "Chapter 1", "1")
            );
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(new[] { foundOrphan }.ToAsyncEnumerable());
            _upscalerJsonHandling
                .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));
            byte[] targetBytes = await File.ReadAllBytesAsync(canonicalUpscaledPath, ct);
            long versionBefore = MutationGateTestSupport.Version([upscaledRoot]);

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                metadata: CreateRealMetadataHandling()
            );
            bool changed = await InvokeCheckForOrphanedFilesAsync(
                checker,
                library,
                CreateScanCache(),
                ct
            );

            Assert.False(changed);
            Assert.True(File.Exists(orphanPath));
            Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(orphanPath, ct));
            Assert.Equal(targetBytes, await File.ReadAllBytesAsync(canonicalUpscaledPath, ct));
            Assert.True(File.Exists(originalPath));
            Assert.True(File.Exists(otherCanonicalOriginal));
            Assert.Empty(GetDeleteQuarantineTempFiles(temp));
            Assert.Equal(versionBefore, MutationGateTestSupport.Version([upscaledRoot]));
            Assert.True(
                HasWarningStartingWith(
                    logger,
                    "Preserving both upscaled archives",
                    "series association is not unambiguous"
                )
            );
            Assert.False(
                HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
            );
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(chapterRelative, reloaded.RelativePath);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_SourceUnderOriginalRoot_PreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true,
            orphanRelativePath: Path.Combine("Old Title", "_upscaled", "Ch1.cbz"),
            orphanSeries: "Old Title",
            orphanUnderNotUpscaledRoot: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([layout.UpscaledRoot]));
        Assert.True(
            HasWarningStartingWith(
                logger,
                "Preserving both upscaled archives",
                "must both lie strictly under the configured upscaled library root"
            )
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_SymlinkedOutsideUpscaledRoot_PreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true,
            createOrphan: false
        );
        string externalDirectory = Path.Combine(layout.Temp, "outside-upscaled-root");
        Directory.CreateDirectory(externalDirectory);
        string externalOrphan = Path.Combine(externalDirectory, "Ch1.cbz");
        byte[] orphanBytes = WriteSupersededOldTitleOrphanArchiveAndRead(
            externalOrphan,
            "Old Title"
        );
        if (
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(layout.OldTitleDirectory, externalDirectory)
            )
        )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }
        Assert.True(File.Exists(layout.OrphanPath));
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.True(File.Exists(externalOrphan));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(externalOrphan, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([layout.UpscaledRoot]));
        Assert.True(
            HasWarningStartingWith(
                logger,
                "Preserving both upscaled archives",
                "must both lie strictly under the configured upscaled library root"
            )
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_TargetChangedAfterSourceMoved_RestoresSourceAndPreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] corruptTargetBytes = "target-replaced-after-source-move"u8.ToArray();
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);
        int hookCalls = 0;
        int poisonHookCalls = 0;
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        checker.TestHooks = new LibraryIntegrityCheckerTestHooks
        {
            AfterSupersededUpscaledSourceMoved = (sourcePath, targetPath) =>
            {
                Interlocked.Increment(ref hookCalls);
                Assert.Equal(layout.OrphanPath, sourcePath);
                Assert.Equal(layout.CanonicalUpscaledPath, targetPath);
                Assert.False(File.Exists(sourcePath));
                Assert.True(File.Exists(targetPath));
                File.WriteAllBytes(targetPath, corruptTargetBytes);
            },
            AfterGuardedArchiveDeleteEpochPoisoned = sourcePath =>
                Interlocked.Increment(ref poisonHookCalls),
        };

        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.Equal(1, Volatile.Read(ref hookCalls));
        Assert.Equal(0, Volatile.Read(ref poisonHookCalls));
        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(
            corruptTargetBytes,
            await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct)
        );
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.True(MutationGateTestSupport.Version([layout.UpscaledRoot]) > versionBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(layout.UpscaledRoot));
        Assert.True(
            HasWarningStartingWith(
                logger,
                "Preserving both upscaled archives",
                "failed after the source entry was moved",
                "the target archive metadata could not be read"
            )
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("byte-identical", StringComparison.Ordinal)
        );
        Assert.True(HasLogEntry(logger, LogLevel.Warning, "Restored superseded upscaled source"));
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == layout.Chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(layout.CanonicalRelative, reloaded.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_PreMoveVerificationRefusal_DoesNotBumpMutationVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        WriteSupersededTargetMarkerFailure(layout, "missing");
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);
        int poisonHookCalls = 0;

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        checker.TestHooks = new LibraryIntegrityCheckerTestHooks
        {
            AfterGuardedArchiveDeleteEpochPoisoned = sourcePath =>
                Interlocked.Increment(ref poisonHookCalls),
        };
        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.Equal(0, Volatile.Read(ref poisonHookCalls));
        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([layout.UpscaledRoot]));
        Assert.True(
            HasWarningStartingWith(
                logger,
                "Preserving both upscaled archives",
                "upscaler.json entry is missing"
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_GuardedSupersededDeleteCleanup_RunsWhileGateHeldAndBeforeVersionRelease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);
        long versionAtCleanup = -1;
        bool gateTrackedAtCleanup = false;
        bool waiterCompletedDuringCleanup = true;
        Task? waiterTask = null;
        int waiterAcquired = 0;
        long waiterSawVersion = -1;
        bool waiterSawOldDirectory = true;
        int hookCalls = 0;
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        checker.TestHooks = new LibraryIntegrityCheckerTestHooks
        {
            BeforeGuardedEmptyDirectoryCleanup = sourcePath =>
            {
                Interlocked.Increment(ref hookCalls);
                Assert.Equal(layout.OrphanPath, sourcePath);
                gateTrackedAtCleanup = LibraryArchiveMutationGate.IsTracked(layout.UpscaledRoot);
                versionAtCleanup = MutationGateTestSupport.Version([layout.UpscaledRoot]);
                async Task ObserveGateReleaseAsync()
                {
                    using LibraryArchiveMutationLease lease =
                        await LibraryArchiveMutationGate.AcquireAsync(
                            [layout.UpscaledRoot],
                            CancellationToken.None
                        );
                    Interlocked.Exchange(ref waiterAcquired, 1);
                    waiterSawVersion = MutationGateTestSupport.Version([layout.UpscaledRoot]);
                    waiterSawOldDirectory = Directory.Exists(layout.OldTitleDirectory);
                }

                waiterTask = ObserveGateReleaseAsync();
                waiterCompletedDuringCleanup = waiterTask.IsCompleted;
                Assert.True(LibraryArchiveMutationGate.ReferencesFor(layout.UpscaledRoot) >= 2);
            },
        };

        bool changed = await checker.CheckIntegrity(layout.Library, ct);

        Assert.True(changed);
        Assert.Equal(1, Volatile.Read(ref hookCalls));
        Assert.True(gateTrackedAtCleanup);
        Assert.Equal(versionBefore, versionAtCleanup);
        Assert.False(waiterCompletedDuringCleanup);
        Assert.False(Directory.Exists(layout.OldTitleDirectory));
        Assert.True(MutationGateTestSupport.Version([layout.UpscaledRoot]) > versionBefore);
        Assert.NotNull(waiterTask);
        await waiterTask!.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(1, Volatile.Read(ref waiterAcquired));
        Assert.True(waiterSawVersion > versionBefore);
        Assert.False(waiterSawOldDirectory);
        Assert.False(LibraryArchiveMutationGate.IsTracked(layout.UpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_CancellationAfterSourceMoved_RestoresSourceAndPreservesTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int hookCalls = 0;
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        checker.TestHooks = new LibraryIntegrityCheckerTestHooks
        {
            AfterSupersededUpscaledSourceMoved = (sourcePath, targetPath) =>
            {
                Interlocked.Increment(ref hookCalls);
                Assert.Equal(layout.OrphanPath, sourcePath);
                Assert.Equal(layout.CanonicalUpscaledPath, targetPath);
                Assert.False(File.Exists(sourcePath));
                Assert.True(File.Exists(targetPath));
                cancellation.Cancel();
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InvokeCheckForOrphanedFilesAsync(
                checker,
                layout.Library,
                CreateScanCache(),
                cancellation.Token
            )
        );

        Assert.Equal(1, Volatile.Read(ref hookCalls));
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.True(MutationGateTestSupport.Version([layout.UpscaledRoot]) > versionBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(layout.UpscaledRoot));
        Assert.True(
            HasLogEntry(logger, LogLevel.Warning, "Restored superseded upscaled source", "canceled")
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == layout.Chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(layout.CanonicalRelative, reloaded.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_ValidAvifTarget_DeletesDifferingOldTitleOrphan()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );

        CreateCbz(
            layout.OriginalPath,
            ("ComicInfo.xml", SupersededComicInfoBytes("New Title", "Chapter 1", "1")),
            ("001.jpg", SupersededJpegPage(1)),
            ("002.jpg", SupersededJpegPage(2))
        );
        CreateCbz(
            layout.CanonicalUpscaledPath,
            ("ComicInfo.xml", SupersededComicInfoBytes("New Title", "Chapter 1", "1")),
            ("upscaler.json", SupersededAvifUpscalerMarkerBytes()),
            ("001.avif", StructuralImageFixtures.AvifWithLargeFtypBox(11)),
            ("002.avif", StructuralImageFixtures.AvifWithLargeFtypBox(12))
        );
        CreateCbz(
            layout.OrphanPath,
            ("ComicInfo.xml", SupersededComicInfoBytes("Old Title", "Chapter 1", "1")),
            ("upscaler.json", SupersededAvifUpscalerMarkerBytes()),
            ("001.avif", SupersededAvifPage(21)),
            ("002.avif", SupersededAvifPage(22))
        );
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );

        bool changed = await checker.CheckIntegrity(layout.Library, ct);

        Assert.True(changed);
        Assert.False(File.Exists(layout.OrphanPath));
        Assert.False(Directory.Exists(layout.OldTitleDirectory));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.True(MutationGateTestSupport.Version([layout.UpscaledRoot]) > versionBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(layout.UpscaledRoot));
        Assert.True(
            HasLogEntry(
                logger,
                LogLevel.Information,
                "Deleted superseded upscaled orphan file",
                "passed strong verification",
                "differing metadata/zip bytes no longer block deletion"
            )
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("unusable pages")
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("byte-identical", StringComparison.Ordinal)
        );
        Assert.False(HasLogEntry(logger, LogLevel.Warning, "Restored superseded upscaled source"));
        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == layout.Chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(layout.CanonicalRelative, reloaded.RelativePath);
    }

    public static IEnumerable<object[]> RealEncoderImageAssets =>
        [
            new object[] { "real.png", ".png" },
            new object[] { "real-baseline.jpg", ".jpg" },
            new object[] { "real-progressive.jpg", ".jpg" },
            new object[] { "real.webp", ".webp" },
            new object[] { "real-animated.webp", ".webp" },
            new object[] { "real.avif", ".avif" },
            new object[] { "real.tiff", ".tiff" },
            new object[] { "real.bmp", ".bmp" },
        ];

    [Theory]
    [MemberData(nameof(RealEncoderImageAssets))]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_WhenTargetIsRealEncoderOutput_DeletesOldTitleOrphan(
        string assetFileName,
        string extension
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] realAssetBytes = LoadRealEncoderImageAsset(assetFileName);
        Assert.NotEmpty(realAssetBytes);
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );

        CreateCbz(
            layout.OriginalPath,
            ("ComicInfo.xml", SupersededComicInfoBytes("New Title", "Chapter 1", "1")),
            ("001.png", LoadRealEncoderImageAsset("real.png"))
        );
        CreateCbz(
            layout.CanonicalUpscaledPath,
            ("ComicInfo.xml", SupersededComicInfoBytes("New Title", "Chapter 1", "1")),
            ("upscaler.json", SupersededUpscalerMarkerBytes()),
            ($"001{extension}", realAssetBytes)
        );
        CreateCbz(
            layout.OrphanPath,
            ("ComicInfo.xml", SupersededComicInfoBytes("Old Title", "Chapter 1", "1")),
            ("upscaler.json", SupersededUpscalerMarkerBytes()),
            ($"001{extension}", realAssetBytes)
        );
        byte[] originalBytes = await File.ReadAllBytesAsync(layout.OriginalPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        Assert.False(
            originalBytes.SequenceEqual(targetBytes),
            "test setup must keep original and target archive bytes distinct"
        );
        Assert.False(
            targetBytes.SequenceEqual(orphanBytes),
            "test setup must keep canonical target and old-title orphan archive bytes distinct"
        );

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );

        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        Assert.True(changed);
        Assert.False(File.Exists(layout.OrphanPath));
        Assert.False(Directory.Exists(layout.OldTitleDirectory));
        Assert.True(File.Exists(layout.OriginalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(layout.OriginalPath, ct));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct));
        Assert.Empty(GetDeleteQuarantineTempFiles(layout.Temp));
        Assert.Empty(
            Directory.EnumerateFileSystemEntries(
                layout.UpscaledRoot,
                ".miwu-delete-*",
                SearchOption.AllDirectories
            )
        );
        Assert.True(
            HasLogEntry(
                logger,
                LogLevel.Information,
                "Deleted superseded upscaled orphan file",
                "passed strong verification",
                "differing metadata/zip bytes no longer block deletion"
            )
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("unusable pages")
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("byte-identical", StringComparison.Ordinal)
        );
        Assert.False(HasLogEntry(logger, LogLevel.Warning, "Restored superseded upscaled source"));
        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == layout.Chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(layout.CanonicalRelative, reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
    }

    private static byte[] LoadRealEncoderImageAsset(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestAssets", "RealImages", fileName);
        Assert.True(File.Exists(path), $"missing real encoder image asset '{path}'");
        return File.ReadAllBytes(path);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_RestoreRefusedBecauseSourceRecreated_LeavesDurableQuarantineTempAndPoisons()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] corruptTargetBytes = "target-replaced-after-source-move"u8.ToArray();
        byte[] sentinelBytes = "sentinel-recreated-at-source"u8.ToArray();
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);
        int hookCalls = 0;
        int poisonHookCalls = 0;
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: CreateRealMetadataHandling()
        );
        checker.TestHooks = new LibraryIntegrityCheckerTestHooks
        {
            AfterSupersededUpscaledSourceMoved = (sourcePath, targetPath) =>
            {
                Interlocked.Increment(ref hookCalls);
                Assert.Equal(layout.OrphanPath, sourcePath);
                Assert.Equal(layout.CanonicalUpscaledPath, targetPath);
                Assert.False(File.Exists(sourcePath));
                Assert.True(File.Exists(targetPath));
                File.WriteAllBytes(targetPath, corruptTargetBytes);
                File.WriteAllBytes(sourcePath, sentinelBytes);
            },
            AfterGuardedArchiveDeleteEpochPoisoned = sourcePath =>
            {
                Interlocked.Increment(ref poisonHookCalls);
                Assert.Equal(layout.OrphanPath, sourcePath);
            },
        };

        bool changed = await InvokeCheckForOrphanedFilesAsync(
            checker,
            layout.Library,
            CreateScanCache(),
            ct
        );

        string tempFile = Assert.Single(
            Directory.GetFiles(
                layout.OldTitleDirectory,
                ".miwu-delete-*.tmp",
                SearchOption.TopDirectoryOnly
            )
        );
        Assert.Equal(1, Volatile.Read(ref hookCalls));
        Assert.Equal(1, Volatile.Read(ref poisonHookCalls));
        Assert.False(changed);
        Assert.True(File.Exists(layout.OrphanPath));
        Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(layout.OrphanPath, ct));
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(tempFile, ct));
        Assert.True(File.Exists(layout.CanonicalUpscaledPath));
        Assert.Equal(
            corruptTargetBytes,
            await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct)
        );
        Assert.True(MutationGateTestSupport.Version([layout.UpscaledRoot]) > versionBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(layout.UpscaledRoot));
        Assert.True(
            HasWarningStartingWith(
                logger,
                "Preserving both upscaled archives",
                "failed after the source entry was moved",
                "the target archive metadata could not be read"
            )
        );
        Assert.True(
            HasLogEntry(
                logger,
                LogLevel.Warning,
                "Refusing to restore superseded upscaled source",
                "the source path already exists again",
                tempFile
            )
        );
        Assert.True(
            HasLogEntry(
                logger,
                LogLevel.Warning,
                "Poisoning library mutation epoch",
                "durable quarantine artifact remains",
                tempFile
            )
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("byte-identical", StringComparison.Ordinal)
        );
        Assert.False(
            HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
        );
        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == layout.Chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(layout.CanonicalRelative, reloaded.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task CheckIntegrity_SupersededUpscaledOrphan_TempDeleteFailureAfterSourceMove_PoisonsAndBumpsMutationVersion()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes are required.");
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        using SupersededOrphanLayout layout = await SetupSupersededOrphanAsync(
            ctx,
            chapterMarkedUpscaled: true
        );
        byte[] orphanBytes = await File.ReadAllBytesAsync(layout.OrphanPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct);
        long versionBefore = MutationGateTestSupport.Version([layout.UpscaledRoot]);
        UnixFileMode originalMode = File.GetUnixFileMode(layout.OldTitleDirectory);
        try
        {
            string probe = Path.Combine(layout.OldTitleDirectory, ".probe-delete");
            await File.WriteAllTextAsync(probe, "probe", ct);
            File.SetUnixFileMode(
                layout.OldTitleDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserExecute
            );
            bool deletionBlocked = false;
            try
            {
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                deletionBlocked = true;
            }

            File.SetUnixFileMode(layout.OldTitleDirectory, originalMode);
            Assert.SkipWhen(
                !deletionBlocked,
                "This user can still delete files from a read-only directory."
            );

            int hookCalls = 0;
            int poisonHookCalls = 0;
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                metadata: CreateRealMetadataHandling()
            );
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                AfterSupersededUpscaledSourceMoved = (sourcePath, targetPath) =>
                {
                    Interlocked.Increment(ref hookCalls);
                    Assert.Equal(layout.OrphanPath, sourcePath);
                    Assert.Equal(layout.CanonicalUpscaledPath, targetPath);
                    Assert.False(File.Exists(sourcePath));
                    Assert.True(File.Exists(targetPath));
                    File.SetUnixFileMode(
                        layout.OldTitleDirectory,
                        UnixFileMode.UserRead | UnixFileMode.UserExecute
                    );
                },
                AfterGuardedArchiveDeleteEpochPoisoned = sourcePath =>
                {
                    Interlocked.Increment(ref poisonHookCalls);
                    Assert.Equal(layout.OrphanPath, sourcePath);
                },
            };

            bool changed = await InvokeCheckForOrphanedFilesAsync(
                checker,
                layout.Library,
                CreateScanCache(),
                ct
            );

            Assert.Equal(1, Volatile.Read(ref hookCalls));
            Assert.Equal(1, Volatile.Read(ref poisonHookCalls));
            Assert.False(changed);
            Assert.False(File.Exists(layout.OrphanPath));
            string tempFile = Assert.Single(
                Directory.GetFiles(
                    layout.OldTitleDirectory,
                    ".miwu-delete-*.tmp",
                    SearchOption.TopDirectoryOnly
                )
            );
            Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(tempFile, ct));
            Assert.True(File.Exists(layout.CanonicalUpscaledPath));
            Assert.Equal(
                targetBytes,
                await File.ReadAllBytesAsync(layout.CanonicalUpscaledPath, ct)
            );
            Assert.True(MutationGateTestSupport.Version([layout.UpscaledRoot]) > versionBefore);
            Assert.False(LibraryArchiveMutationGate.IsTracked(layout.UpscaledRoot));
            Assert.True(
                HasWarningStartingWith(
                    logger,
                    "Preserving both upscaled archives",
                    "could not delete the temporary quarantine copy",
                    tempFile
                )
            );
            Assert.True(
                HasLogEntry(
                    logger,
                    LogLevel.Warning,
                    "Poisoning library mutation epoch",
                    "durable quarantine artifact remains",
                    tempFile
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("byte-identical", StringComparison.Ordinal)
            );
            Assert.False(
                HasLogEntry(logger, LogLevel.Information, "Deleted superseded upscaled orphan file")
            );
        }
        finally
        {
            if (Directory.Exists(layout.OldTitleDirectory))
            {
                File.SetUnixFileMode(layout.OldTitleDirectory, originalMode);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OtherSeriesOldTitleNotInOtherTitles_NotStolen(
        bool chapterMarkedUpscaled
    )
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        var otherManga = new Manga { PrimaryTitle = "Other New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        string otherOldFull = Path.Combine(lib.UpscaledLibraryPath!, "Other Old", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(otherOldFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(otherOldFull, "other old up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        lib.MangaSeries.Add(otherManga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            otherOldFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), otherOldFull, StringComparison.Ordinal)
                        ? new ExtractedMetadata("Other Old", "Chapter 1", "1")
                        : new ExtractedMetadata("New Title", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.Equal(chapterMarkedUpscaled, changed);
        Assert.True(File.Exists(otherOldFull));
        Assert.Equal("other old up", await File.ReadAllTextAsync(otherOldFull, ct));
        Assert.True(Directory.Exists(Path.GetDirectoryName(otherOldFull)!));
        Assert.False(File.Exists(canonicalUpscaledFull));
        Assert.True(File.Exists(originalFull));
        Assert.Equal("orig", await File.ReadAllTextAsync(originalFull, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_RecursiveFallback_CurrentTitleSubdirectoryOwnedByPath_RelocatedAndAdopted()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string oldUpscaledFull = Path.Combine(
            lib.UpscaledLibraryPath!,
            "New Title",
            "Nested",
            "Ch1.cbz"
        );
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(oldUpscaledFull, "nested up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            oldUpscaledFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), originalFull, StringComparison.Ordinal)
                        ? new ExtractedMetadata("New Title", "Chapter 1", "1")
                        // The candidate has no series metadata, so ownership comes from its
                        // current-title directory path alone.
                        : new ExtractedMetadata(string.Empty, "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var checker = CreateChecker(ctx, new GenericFileSystem());
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.False(File.Exists(oldUpscaledFull));
        Assert.True(File.Exists(canonicalUpscaledFull));
        Assert.Equal("nested up", await File.ReadAllTextAsync(canonicalUpscaledFull, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                canonicalUpscaledFull,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Manga_InductsMissingChapterEntityFromDisk()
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

        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        var otherManga = new Manga { PrimaryTitle = "Other Series", Library = lib };
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        ctx.MangaSeries.Add(otherManga);
        await ctx.SaveChangesAsync(ct);
        int targetMangaId = manga.Id;

        string oldRel = Path.Combine("Old Title", "Ch1.cbz");
        string oldOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, oldRel);
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string canonicalPath = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string otherPath = Path.Combine(lib.NotUpscaledLibraryPath, "Other Series", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(otherPath)!);
        await File.WriteAllTextAsync(oldOriginalPath, "orig content", ct);
        await File.WriteAllTextAsync(otherPath, "other content", ct);

        var foundOriginal = new FoundChapter(
            "Ch1.cbz",
            oldRel,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        var foundOther = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Other Series", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Other Series", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundOriginal, foundOther }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));
        StubStatefulMetadata(path =>
            string.Equals(path, canonicalPath, StringComparison.Ordinal)
            || string.Equals(path, oldOriginalPath, StringComparison.Ordinal)
                ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                : new ExtractedMetadata("New Title", "Chapter 1", "1")
        );

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(manga, ct);

        Assert.True(changed);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        var created = await ctx.Chapters.FirstAsync(ct);
        Assert.Equal(targetMangaId, created.MangaId);
        Assert.Equal(canonicalRelative, created.RelativePath);
        Assert.False(created.IsUpscaled);
        Assert.False(File.Exists(oldOriginalPath));
        Assert.True(File.Exists(canonicalPath));
        Assert.Equal("orig content", await File.ReadAllTextAsync(canonicalPath, ct));
        Assert.True(File.Exists(otherPath));
        Assert.Equal("other content", await File.ReadAllTextAsync(otherPath, ct));
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                canonicalPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Title")
            );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Chapter_ScopedInductionReconcilesSameMangaAndDoesNotStealOtherSeries()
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

        var manga = new Manga { PrimaryTitle = "Target Series", Library = lib };
        var otherManga = new Manga { PrimaryTitle = "Other Series", Library = lib };
        string existingRelative = Path.Combine("Target Series", "Ch1.cbz");
        string existingPath = Path.Combine(lib.NotUpscaledLibraryPath, existingRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(existingPath)!);
        await File.WriteAllTextAsync(existingPath, "orig1", ct);
        var existingChapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = existingRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(existingChapter);
        lib.MangaSeries.Add(manga);
        lib.MangaSeries.Add(otherManga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);
        int targetMangaId = manga.Id;

        string inductionRelative = Path.Combine("Target Series", "Ch2.cbz");
        string inductionPath = Path.Combine(lib.NotUpscaledLibraryPath, inductionRelative);
        string otherRelative = Path.Combine("Other Series", "Ch2.cbz");
        string otherPath = Path.Combine(lib.NotUpscaledLibraryPath, otherRelative);
        await File.WriteAllTextAsync(inductionPath, "orig2", ct);
        Directory.CreateDirectory(Path.GetDirectoryName(otherPath)!);
        await File.WriteAllTextAsync(otherPath, "other2", ct);

        var foundInduction = new FoundChapter(
            "Ch2.cbz",
            inductionRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Target Series", "Chapter 2", "2")
        );
        var foundOther = new FoundChapter(
            "Ch2.cbz",
            otherRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Other Series", "Chapter 2", "2")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundInduction, foundOther }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), inductionPath, StringComparison.Ordinal)
                        ? new ExtractedMetadata("Target Series", "Chapter 2", "2")
                        : new ExtractedMetadata("Target Series", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(existingChapter, ct);

        Assert.True(changed);
        Assert.Equal(2, await ctx.Chapters.CountAsync(ct));
        var created = await ctx
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.RelativePath == inductionRelative, ct);
        Assert.NotNull(created);
        Assert.Equal(targetMangaId, created!.MangaId);
        Assert.False(created.IsUpscaled);
        Assert.True(File.Exists(inductionPath));
        Assert.Equal("orig2", await File.ReadAllTextAsync(inductionPath, ct));
        Assert.True(File.Exists(otherPath));
        Assert.Equal("other2", await File.ReadAllTextAsync(otherPath, ct));
        Assert.False(await ctx.Chapters.AnyAsync(c => c.RelativePath == otherRelative, ct));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_NullOrEmptyUpscaledPath_HandlesOrphanFilesWithoutMovingOrDeleting(
        string? upscaledPathValue
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledPathValue,
        };
        Directory.CreateDirectory(notRoot);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string existingRelative = Path.Combine("Series", "Ch1.cbz");
        string existingPath = Path.Combine(notRoot, existingRelative);
        string inductionRelative = Path.Combine("Series", "Ch2.cbz");
        string inductionPath = Path.Combine(notRoot, inductionRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(existingPath)!);
        await File.WriteAllTextAsync(existingPath, "orig1", ct);
        await File.WriteAllTextAsync(inductionPath, "orig2", ct);

        var existingChapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = existingRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(existingChapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string orphanOldDir = Path.Combine(notRoot, "Old Dir", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(orphanOldDir)!);
        await File.WriteAllTextAsync(orphanOldDir, "orphan up", ct);

        var foundOrphanUpscale = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Dir", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        var foundInduction = new FoundChapter(
            "Ch2.cbz",
            inductionRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 2", "2")
        );
        _chapterRecognition
            .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundOrphanUpscale, foundInduction }.ToAsyncEnumerable());
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                Task.FromResult<UpscalerProfileJsonDto?>(
                    string.Equals(ci.ArgAt<string>(0), orphanOldDir, StringComparison.Ordinal)
                        ? new UpscalerProfileJsonDto
                        {
                            Name = "P",
                            UpscalerMethod = UpscalerMethod.MangaJaNai,
                            ScalingFactor = 2,
                            CompressionFormat = CompressionFormat.Avif,
                            Quality = 50,
                        }
                        : null
                )
            );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(ci.Arg<string>(), inductionPath, StringComparison.Ordinal)
                        ? new ExtractedMetadata("Series", "Chapter 2", "2")
                        : new ExtractedMetadata("Series", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.True(changed);
        Assert.Equal(2, await ctx.Chapters.CountAsync(ct));
        Assert.True(File.Exists(existingPath));
        Assert.Equal("orig1", await File.ReadAllTextAsync(existingPath, ct));
        Assert.True(File.Exists(orphanOldDir));
        Assert.Equal("orphan up", await File.ReadAllTextAsync(orphanOldDir, ct));
        Assert.True(File.Exists(inductionPath));
        Assert.Equal("orig2", await File.ReadAllTextAsync(inductionPath, ct));
        var reloadedExisting = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == existingChapter.Id, ct);
        Assert.Equal(existingRelative, reloadedExisting.RelativePath);
        Assert.False(reloadedExisting.IsUpscaled);
        var created = await ctx
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.RelativePath == inductionRelative, ct);
        Assert.NotNull(created);
        Assert.False(created!.IsUpscaled);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_RealCorruptCbz_ReportsNeedsAttentionAndPreservesArchives(
        bool corruptOriginal
    )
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

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string rel = Path.Combine("Series", "Ch1.cbz");
        string originalPath = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        string upscaledPath = Path.Combine(lib.UpscaledLibraryPath!, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);

        byte[] corruptBytes = Encoding.UTF8.GetBytes("not a valid zip archive");
        if (corruptOriginal)
        {
            await File.WriteAllBytesAsync(originalPath, corruptBytes, ct);
            CreateCbz(
                upscaledPath,
                ("001.png", Encoding.UTF8.GetBytes("up page")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
        }
        else
        {
            CreateCbz(
                originalPath,
                ("001.png", Encoding.UTF8.GetBytes("orig page")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            await File.WriteAllBytesAsync(upscaledPath, corruptBytes, ct);
        }

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        byte[] originalBefore = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] upscaledBefore = await File.ReadAllBytesAsync(upscaledPath, ct);

        var realMetadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger, metadata: realMetadata);

        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(originalPath));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(originalBefore, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.Equal(upscaledBefore, await File.ReadAllBytesAsync(upscaledPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(rel, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.Equal(0, await ctx.PersistedTasks.CountAsync(ct));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalRecovery_DoesNotStealOtherSeriesFileWithStaleMetadata()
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
        var mangaA = new Manga { PrimaryTitle = "Manga A", Library = lib };
        var mangaB = new Manga { PrimaryTitle = "Manga B", Library = lib };
        string aRelative = Path.Combine("Manga A", "Ch1.cbz");
        string bRelative = Path.Combine("Manga B", "Ch1.cbz");
        var chapterA = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = aRelative,
            Manga = mangaA,
        };
        var chapterB = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = bRelative,
            Manga = mangaB,
            IsUpscaled = true,
        };
        mangaA.Chapters.Add(chapterA);
        mangaB.Chapters.Add(chapterB);
        lib.MangaSeries.Add(mangaA);
        lib.MangaSeries.Add(mangaB);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string bOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, bRelative);
        string bUpscaledPath = Path.Combine(lib.UpscaledLibraryPath!, bRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(bOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(bUpscaledPath)!);
        CreateCbz(
            bOriginalPath,
            ("001.png", Encoding.UTF8.GetBytes("manga b original page")),
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>Manga A</Series><Title>Chapter 1</Title><Number>1</Number></ComicInfo>"
                )
            )
        );
        CreateCbz(
            bUpscaledPath,
            ("001.png", Encoding.UTF8.GetBytes("manga b upscaled page")),
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>Manga B</Series><Title>Chapter 1</Title><Number>1</Number></ComicInfo>"
                )
            )
        );
        byte[] bOriginalBytes = await File.ReadAllBytesAsync(bOriginalPath, ct);
        byte[] bUpscaledBytes = await File.ReadAllBytesAsync(bUpscaledPath, ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
            {
                string path = NormalizePath(ci.Arg<string>());
                if (string.Equals(path, NormalizePath(bOriginalPath), StringComparison.Ordinal))
                {
                    // Stale metadata on Manga B's original wrongly names Manga A.
                    return Task.FromResult(new ExtractedMetadata("Manga A", "Chapter 1", "1"));
                }

                if (string.Equals(path, NormalizePath(bUpscaledPath), StringComparison.Ordinal))
                {
                    return Task.FromResult(new ExtractedMetadata("Manga B", "Chapter 1", "1"));
                }

                return Task.FromResult(new ExtractedMetadata("Manga A", "Chapter 1", "1"));
            });
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });
        StubPagesEqualOnlyFor(
            bOriginalPath,
            bUpscaledPath,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapterA, ct);

        Assert.True(changed);
        Assert.True(File.Exists(bOriginalPath));
        Assert.True(await BytesUnchangedAsync(bOriginalPath, bOriginalBytes, ct));
        AssertReadableCbz(bOriginalPath, "manga b original page", "Manga A");
        Assert.True(File.Exists(bUpscaledPath));
        Assert.True(await BytesUnchangedAsync(bUpscaledPath, bUpscaledBytes, ct));
        AssertReadableCbz(bUpscaledPath, "manga b upscaled page", "Manga B");
        Assert.True(ArchiveFileSafety.IsDefinitelyDistinctEntry(bOriginalPath, bUpscaledPath));
        Assert.False(File.Exists(Path.Combine(lib.NotUpscaledLibraryPath, aRelative)));
        var reloadedA = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapterA.Id, ct);
        Assert.Equal(aRelative, reloadedA.RelativePath);
        Assert.Equal(2, await ctx.Chapters.CountAsync(ct));
        var reloadedB = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapterB.Id, ct);
        Assert.Equal(bRelative, reloadedB.RelativePath);
        Assert.True(reloadedB.IsUpscaled);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "another chapter's original archive path",
                StringComparison.Ordinal
            )
        );
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());

        bool bChanged = await checker.CheckIntegrity(chapterB, ct);
        Assert.True(bChanged);
        Assert.True(File.Exists(bOriginalPath));
        Assert.True(await BytesUnchangedAsync(bOriginalPath, bOriginalBytes, ct));
        AssertReadableCbz(bOriginalPath, "manga b original page", "Manga A");
        Assert.True(File.Exists(bUpscaledPath));
        Assert.True(await BytesUnchangedAsync(bUpscaledPath, bUpscaledBytes, ct));
        AssertReadableCbz(bUpscaledPath, "manga b upscaled page", "Manga B");
        var reloadedBAfter = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == chapterB.Id, ct);
        Assert.Equal(bRelative, reloadedBAfter.RelativePath);
        Assert.True(reloadedBAfter.IsUpscaled);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                bOriginalPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "Manga B")
            );
    }

    [Theory]
    [InlineData("Manga A", "Manga B")]
    [InlineData("Manga B", "Manga A")]
    [InlineData("Manga A", "Unknown Series")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalRecovery_ConflictingOwnership_RejectedAndPreserved(
        string candidateDirectory,
        string candidateMetadataSeries
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notUpscaledRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var mangaA = new Manga { PrimaryTitle = "Manga A", Library = lib };
        var mangaB = new Manga { PrimaryTitle = "Manga B", Library = lib };
        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(mangaA);
        ctx.MangaSeries.Add(mangaB);
        await ctx.SaveChangesAsync(ct);

        string chapterRelative = Path.Combine("Missing", "Ch1.cbz");
        string upscaledPath = Path.Combine(upscaledRoot, chapterRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        CreateCbz(
            upscaledPath,
            ("001.png", Encoding.UTF8.GetBytes("upscaled page bytes")),
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>Manga A</Series><Title>Chapter 1</Title><Number>1</Number></ComicInfo>"
                )
            )
        );
        byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = chapterRelative,
            Manga = mangaA,
            IsUpscaled = true,
        };
        mangaA.Chapters.Add(chapter);
        await ctx.SaveChangesAsync(ct);

        string candidateRelative = Path.Combine(candidateDirectory, "Ch1.cbz");
        string candidatePath = Path.Combine(notUpscaledRoot, candidateRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(candidatePath)!);
        CreateCbz(
            candidatePath,
            ("001.png", Encoding.UTF8.GetBytes("candidate page bytes")),
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    $"<ComicInfo><Series>{candidateMetadataSeries}</Series><Title>Chapter 1</Title><Number>1</Number></ComicInfo>"
                )
            )
        );
        byte[] candidateBytes = await File.ReadAllBytesAsync(candidatePath, ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
            {
                string path = NormalizePath(ci.Arg<string>());
                return Task.FromResult(
                    string.Equals(path, NormalizePath(candidatePath), StringComparison.Ordinal)
                        ? new ExtractedMetadata(candidateMetadataSeries, "Chapter 1", "1")
                        : new ExtractedMetadata("Manga A", "Chapter 1", "1")
                );
            });
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(candidatePath));
        Assert.True(
            await BytesUnchangedAsync(candidatePath, candidateBytes, ct),
            "The conflicting candidate original archive must survive byte-for-byte."
        );
        AssertReadableCbz(candidatePath, "candidate page bytes", candidateMetadataSeries);
        Assert.True(File.Exists(upscaledPath));
        Assert.True(
            await BytesUnchangedAsync(upscaledPath, upscaledBytes, ct),
            "The upscaled archive must survive byte-for-byte."
        );
        AssertReadableCbz(upscaledPath, "upscaled page bytes", "Manga A");
        Assert.True(
            ArchiveFileSafety.IsDefinitelyDistinctEntry(candidatePath, upscaledPath),
            "The candidate original and the upscaled archive must be separate physical files."
        );
        Assert.False(candidateBytes.AsSpan().SequenceEqual(upscaledBytes));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(chapterRelative, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        if (!string.Equals(candidateDirectory, "Manga A", StringComparison.Ordinal))
        {
            Assert.False(File.Exists(Path.Combine(notUpscaledRoot, "Manga A", "Ch1.cbz")));
        }

        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("ownership conflicts", StringComparison.Ordinal)
        );
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("could not be verified", StringComparison.Ordinal)
        );

        // A repeated scan must not fall back to treating the blocked candidate as a missing
        // original: the chapter row, the blocked candidate and the upscaled archive all survive.
        bool changedAgain = await checker.CheckIntegrity(chapter, ct);
        Assert.True(changedAgain);
        Assert.True(File.Exists(candidatePath));
        Assert.True(
            await BytesUnchangedAsync(candidatePath, candidateBytes, ct),
            "A repeated scan must leave the conflicting candidate original archive byte-for-byte intact."
        );
        AssertReadableCbz(candidatePath, "candidate page bytes", candidateMetadataSeries);
        Assert.True(File.Exists(upscaledPath));
        Assert.True(
            await BytesUnchangedAsync(upscaledPath, upscaledBytes, ct),
            "A repeated scan must leave the upscaled archive byte-for-byte intact."
        );
        AssertReadableCbz(upscaledPath, "upscaled page bytes", "Manga A");
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        var reloadedAgain = await ctx
            .Chapters.AsNoTracking()
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(chapterRelative, reloadedAgain.RelativePath);
        Assert.True(reloadedAgain.IsUpscaled);
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalRecovery_AmbiguousOwnership_LeavesUntouchedAndWarns()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library { Name = "Lib", NotUpscaledLibraryPath = temp };
        Directory.CreateDirectory(temp);
        var manga = new Manga { PrimaryTitle = "Manga A", Library = lib };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Missing", "Ch1.cbz"),
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string canonicalPath = Path.Combine(temp, "Manga A", "Ch1.cbz");
        string legacyPath = Path.Combine(temp, "Legacy", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
        await File.WriteAllTextAsync(canonicalPath, "canonical candidate", ct);
        await File.WriteAllTextAsync(legacyPath, "legacy candidate", ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Manga A", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(canonicalPath));
        Assert.Equal("canonical candidate", await File.ReadAllTextAsync(canonicalPath, ct));
        Assert.True(File.Exists(legacyPath));
        Assert.Equal("legacy candidate", await File.ReadAllTextAsync(legacyPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(Path.Combine("Missing", "Ch1.cbz"), reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("multiple possible original files", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_StaleDuplicateUpscaledOrphan_SymlinkAlias_DoesNotDeleteOnlyPhysicalFile()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalPath = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaled = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaled)!);
        await File.WriteAllTextAsync(originalPath, "orig", ct);
        await File.WriteAllTextAsync(canonicalUpscaled, "physical up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string oldTitleLink = Path.Combine(lib.UpscaledLibraryPath!, "Old Title");
        Assert.SkipWhen(
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(
                    oldTitleLink,
                    Path.GetDirectoryName(canonicalUpscaled)!
                )
            ),
            "Symbolic links are not supported in this environment."
        );

        string aliasUpscaledPath = Path.Combine(oldTitleLink, "Ch1.cbz");
        Assert.True(File.Exists(aliasUpscaledPath));

        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            Path.Combine("Old Title", "Ch1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Old Title", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(lib.NotUpscaledLibraryPath, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(lib.UpscaledLibraryPath!, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        StubPagesEqualOnlyFor(
            originalPath,
            canonicalUpscaled,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.False(changed);
        Assert.True(File.Exists(canonicalUpscaled));
        Assert.Equal("physical up", await File.ReadAllTextAsync(canonicalUpscaled, ct));
        Assert.True(File.Exists(aliasUpscaledPath));
        Assert.Equal("physical up", await File.ReadAllTextAsync(aliasUpscaledPath, ct));
        Assert.True(Directory.Exists(Path.GetDirectoryName(canonicalUpscaled)!));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "resolves to the same physical file as canonical upscale",
                StringComparison.Ordinal
            )
        );
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_InvalidUpscaleSymlinkAliasOfOriginal_PreservesOnlyPhysicalFile(
        bool isUpscaled
    )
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
        string relative = Path.Combine("Series", "Ch1.cbz");
        string originalFullPath = Path.Combine(lib.NotUpscaledLibraryPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFullPath)!);
        await File.WriteAllTextAsync(originalFullPath, "orig physical bytes", ct);

        string upscaledSeriesLink = Path.Combine(lib.UpscaledLibraryPath!, "Series");
        Assert.SkipWhen(
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(
                    upscaledSeriesLink,
                    Path.GetDirectoryName(originalFullPath)!
                )
            ),
            "Symbolic links are not supported in this environment."
        );

        string aliasUpscaledPath = Path.Combine(upscaledSeriesLink, "Ch1.cbz");
        Assert.True(File.Exists(aliasUpscaledPath));

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = relative,
            Manga = manga,
            IsUpscaled = isUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult(false));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new PageDifferenceResult([], ["Extra.png"]));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(originalFullPath));
        Assert.Equal("orig physical bytes", await File.ReadAllTextAsync(originalFullPath, ct));
        Assert.True(File.Exists(aliasUpscaledPath));
        Assert.Equal("orig physical bytes", await File.ReadAllTextAsync(aliasUpscaledPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(isUpscaled, reloaded.IsUpscaled);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "Refusing to verify upscaled chapter",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("same physical file", StringComparison.Ordinal)
        );
        await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        await _metadata
            .DidNotReceive()
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>());
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissing_UpscaledSymlinkAliasOfCanonicalOriginal_DoesNotDeleteIt()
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
        var mangaA = new Manga { PrimaryTitle = "Series", Library = lib };
        var mangaB = new Manga { PrimaryTitle = "Other Series", Library = lib };
        var chapterA = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Missing", "Ch1.cbz"),
            Manga = mangaA,
            IsUpscaled = true,
        };
        mangaA.Chapters.Add(chapterA);
        lib.MangaSeries.Add(mangaA);
        lib.MangaSeries.Add(mangaB);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string canonicalOriginalRelative = Path.Combine("Series", "Ch1.cbz");
        string canonicalOriginalPath = Path.Combine(
            lib.NotUpscaledLibraryPath,
            canonicalOriginalRelative
        );
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalOriginalPath)!);
        await File.WriteAllTextAsync(canonicalOriginalPath, "canonical original bytes", ct);

        string upscaledMissingLink = Path.Combine(lib.UpscaledLibraryPath!, "Missing");
        Assert.SkipWhen(
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(
                    upscaledMissingLink,
                    Path.GetDirectoryName(canonicalOriginalPath)!
                )
            ),
            "Symbolic links are not supported in this environment."
        );

        string aliasUpscaledPath = Path.Combine(upscaledMissingLink, "Ch1.cbz");
        Assert.True(File.Exists(aliasUpscaledPath));

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Other Series", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapterA, ct);

        Assert.True(changed);
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal(
            "canonical original bytes",
            await File.ReadAllTextAsync(canonicalOriginalPath, ct)
        );
        Assert.True(File.Exists(aliasUpscaledPath));
        Assert.Equal(
            "canonical original bytes",
            await File.ReadAllTextAsync(aliasUpscaledPath, ct)
        );
        var reloadedA = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapterA.Id, ct);
        Assert.Equal(chapterA.RelativePath, reloadedA.RelativePath);
        Assert.True(reloadedA.IsUpscaled);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "could not be verified as owned by this series",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UpscaledSymlinkAliasOfOtherChapterOriginal_DoesNotDeleteOriginal()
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
        var mangaA = new Manga { PrimaryTitle = "Series A", Library = lib };
        var mangaB = new Manga { PrimaryTitle = "Series B", Library = lib };
        string aRelative = Path.Combine("Missing", "Ch1.cbz");
        string bRelative = Path.Combine("Series B", "Ch1.cbz");
        var chapterA = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = aRelative,
            Manga = mangaA,
            IsUpscaled = true,
        };
        var chapterB = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = bRelative,
            Manga = mangaB,
        };
        mangaA.Chapters.Add(chapterA);
        mangaB.Chapters.Add(chapterB);
        lib.MangaSeries.Add(mangaA);
        lib.MangaSeries.Add(mangaB);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string bOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, bRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(bOriginalPath)!);
        await File.WriteAllTextAsync(bOriginalPath, "series b original bytes", ct);

        string upscaledMissingLink = Path.Combine(lib.UpscaledLibraryPath!, "Missing");
        Assert.SkipWhen(
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(
                    upscaledMissingLink,
                    Path.GetDirectoryName(bOriginalPath)!
                )
            ),
            "Symbolic links are not supported in this environment."
        );

        string aliasUpscaledPath = Path.Combine(upscaledMissingLink, "Ch1.cbz");
        Assert.True(File.Exists(aliasUpscaledPath));

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series B", "Chapter 1", "1")));

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapterA, ct);

        Assert.True(changed);
        Assert.True(File.Exists(bOriginalPath));
        Assert.Equal("series b original bytes", await File.ReadAllTextAsync(bOriginalPath, ct));
        Assert.True(File.Exists(aliasUpscaledPath));
        Assert.Equal("series b original bytes", await File.ReadAllTextAsync(aliasUpscaledPath, ct));
        var reloadedA = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapterA.Id, ct);
        Assert.Equal(aRelative, reloadedA.RelativePath);
        Assert.True(reloadedA.IsUpscaled);
        var reloadedB = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapterB.Id, ct);
        Assert.Equal(bRelative, reloadedB.RelativePath);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "could not be verified as owned by this series",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissing_UpscaledSymlinkAliasOfLegacyOriginal_DoesNotDeleteIt()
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Missing", "Ch1.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string legacyOriginalPath = Path.Combine(
            lib.NotUpscaledLibraryPath,
            "Legacy Old Title",
            "Ch1.cbz"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(legacyOriginalPath)!);
        await File.WriteAllTextAsync(legacyOriginalPath, "legacy original bytes", ct);

        string upscaledMissingLink = Path.Combine(lib.UpscaledLibraryPath!, "Missing");
        Assert.SkipWhen(
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(
                    upscaledMissingLink,
                    Path.GetDirectoryName(legacyOriginalPath)!
                )
            ),
            "Symbolic links are not supported in this environment."
        );

        string aliasUpscaledPath = Path.Combine(upscaledMissingLink, "Ch1.cbz");
        Assert.True(File.Exists(aliasUpscaledPath));

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Legacy Old Title", "Chapter 1", "1")));

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(legacyOriginalPath));
        Assert.Equal("legacy original bytes", await File.ReadAllTextAsync(legacyOriginalPath, ct));
        Assert.True(File.Exists(aliasUpscaledPath));
        Assert.Equal("legacy original bytes", await File.ReadAllTextAsync(aliasUpscaledPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(chapter.RelativePath, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "could not be verified as owned by this series",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMissing_NoCandidate_AliasedUpscaledFile_RefusedDeletionAndRowRemoved()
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
        var mangaA = new Manga { PrimaryTitle = "Series A", Library = lib };
        var mangaB = new Manga { PrimaryTitle = "Series B", Library = lib };
        string aRelative = Path.Combine("Missing", "Ch1.cbz");
        string bRelative = Path.Combine("Series B", "Ch2.cbz");
        var chapterA = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = aRelative,
            Manga = mangaA,
            IsUpscaled = true,
        };
        var chapterB = new Chapter
        {
            FileName = "Ch2.cbz",
            RelativePath = bRelative,
            Manga = mangaB,
        };
        mangaA.Chapters.Add(chapterA);
        mangaB.Chapters.Add(chapterB);
        lib.MangaSeries.Add(mangaA);
        lib.MangaSeries.Add(mangaB);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string bOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, bRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(bOriginalPath)!);
        await File.WriteAllTextAsync(bOriginalPath, "series b original bytes", ct);

        string aliasUpscaledPath = Path.Combine(lib.UpscaledLibraryPath!, aRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(aliasUpscaledPath)!);
        Assert.SkipWhen(
            !TryCreateLink(() => File.CreateSymbolicLink(aliasUpscaledPath, bOriginalPath)),
            "Symbolic links are not supported in this environment."
        );
        Assert.True(File.Exists(aliasUpscaledPath));

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series B", "Chapter 2", "2")));

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapterA, ct);

        Assert.True(changed);
        Assert.Null(
            await ctx.Chapters.AsNoTracking().FirstOrDefaultAsync(c => c.Id == chapterA.Id, ct)
        );
        var reloadedB = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapterB.Id, ct);
        Assert.Equal(bRelative, reloadedB.RelativePath);
        Assert.True(File.Exists(bOriginalPath));
        Assert.Equal("series b original bytes", await File.ReadAllTextAsync(bOriginalPath, ct));
        Assert.True(File.Exists(aliasUpscaledPath));
        Assert.Equal("series b original bytes", await File.ReadAllTextAsync(aliasUpscaledPath, ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "Refusing to delete upscaled chapter",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("same physical file", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_InvalidUpscaleSymlinkAliasOfOtherChapterOriginal_PreservesOriginal()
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
        var mangaA = new Manga { PrimaryTitle = "Series A", Library = lib };
        var mangaB = new Manga { PrimaryTitle = "Series B", Library = lib };
        string aRelative = Path.Combine("Series A", "Ch1.cbz");
        string bRelative = Path.Combine("Series B", "Ch1.cbz");
        string aOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, aRelative);
        string bOriginalPath = Path.Combine(lib.NotUpscaledLibraryPath, bRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(aOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(bOriginalPath)!);
        await File.WriteAllTextAsync(aOriginalPath, "series a original bytes", ct);
        await File.WriteAllTextAsync(bOriginalPath, "series b original bytes", ct);

        string upscaledSeriesLink = Path.Combine(lib.UpscaledLibraryPath!, "Series A");
        Assert.SkipWhen(
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(
                    upscaledSeriesLink,
                    Path.GetDirectoryName(bOriginalPath)!
                )
            ),
            "Symbolic links are not supported in this environment."
        );

        string aliasUpscaledPath = Path.Combine(upscaledSeriesLink, "Ch1.cbz");
        Assert.True(File.Exists(aliasUpscaledPath));

        var chapterA = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = aRelative,
            Manga = mangaA,
            IsUpscaled = true,
        };
        var chapterB = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = bRelative,
            Manga = mangaB,
        };
        mangaA.Chapters.Add(chapterA);
        mangaB.Chapters.Add(chapterB);
        lib.MangaSeries.Add(mangaA);
        lib.MangaSeries.Add(mangaB);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult(false));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series A", "Chapter 1", "1")));
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new PageDifferenceResult([], ["Extra.png"]));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapterA, ct);

        Assert.True(changed);
        Assert.True(File.Exists(aOriginalPath));
        Assert.Equal("series a original bytes", await File.ReadAllTextAsync(aOriginalPath, ct));
        Assert.True(File.Exists(bOriginalPath));
        Assert.Equal("series b original bytes", await File.ReadAllTextAsync(bOriginalPath, ct));
        Assert.True(File.Exists(aliasUpscaledPath));
        Assert.Equal("series b original bytes", await File.ReadAllTextAsync(aliasUpscaledPath, ct));
        var reloadedA = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapterA.Id, ct);
        Assert.True(reloadedA.IsUpscaled);
        var reloadedB = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapterB.Id, ct);
        Assert.Equal(bRelative, reloadedB.RelativePath);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "Refusing to verify upscaled chapter",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("same physical file", StringComparison.Ordinal)
        );
        await _metadata
            .DidNotReceive()
            .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>());
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_LoadsChapterOriginalPathIndexOncePerScan()
    {
        // Regression guard: the alias guard used to reload every manga (with titles) and every
        // chapter of the library for each chapter, so a library scan issued O(N) full-library
        // loads. The scan cache must load the library-wide chapter original path index once.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string temp = Directory.CreateTempSubdirectory().FullName;
        string dbFile = Path.Combine(temp, "scan-cache.db");
        var interceptor = new CountingCommandInterceptor();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite($"Data Source={dbFile}")
            .AddInterceptors(interceptor)
            .Options;
        var factory = new OptionsDbContextFactory(options);
        try
        {
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
                UpscaledLibraryPath = Path.Combine(temp, "up"),
            };
            Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
            Directory.CreateDirectory(lib.UpscaledLibraryPath!);
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            const int chapterCount = 8;
            for (int i = 1; i <= chapterCount; i++)
            {
                string relative = Path.Combine("Series", $"Ch{i}.cbz");
                string originalPath = Path.Combine(lib.NotUpscaledLibraryPath, relative);
                string upscaledPath = Path.Combine(lib.UpscaledLibraryPath!, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                await File.WriteAllTextAsync(originalPath, $"orig {i}", ct);
                await File.WriteAllTextAsync(upscaledPath, $"up {i}", ct);
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Ch{i}.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = true,
                    }
                );
            }

            lib.MangaSeries.Add(manga);

            await using (ApplicationDbContext seed = factory.CreateDbContext())
            {
                await seed.Database.EnsureCreatedAsync(ct);
                seed.Libraries.Add(lib);
                await seed.SaveChangesAsync(ct);
            }

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));

            await using ApplicationDbContext ctx = factory.CreateDbContext();
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                factory: factory
            );

            interceptor.Reset();
            bool changed = await checker.CheckIntegrity(lib, ct);

            Assert.False(changed);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            Assert.Equal(chapterCount, await ctx.Chapters.CountAsync(ct));

            // Expected: one shared scan-cache library graph/index load; a per-chapter reload would
            // produce chapterCount + 1 such queries.
            int libraryWideTitleLoads = interceptor.Commands.Count(command =>
                command.Contains("FROM \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
                && command.Contains("MangaAlternativeTitles", StringComparison.OrdinalIgnoreCase)
            );
            Assert.Equal(1, libraryWideTitleLoads);

            // Stored-title lookups are per-manga cached, not per chapter.
            int mangaAlternativeTitleCommands = interceptor.Commands.Count(command =>
                command.Contains(
                    "FROM \"MangaAlternativeTitles\"",
                    StringComparison.OrdinalIgnoreCase
                ) && !command.Contains("FROM \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
            );
            Assert.InRange(mangaAlternativeTitleCommands, 1, 3);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("New Title", "Other Series")]
    [InlineData("Other Series", "New Title")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_AlternateUpscaleOwnershipConflict_NotRelocatedOrAdopted(
        string candidateDirectory,
        string candidateMetadataSeries
    )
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
        var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
        var otherManga = new Manga { PrimaryTitle = "Other Series", Library = lib };
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string originalFull = Path.Combine(lib.NotUpscaledLibraryPath, canonicalRelative);
        string canonicalUpscaledFull = Path.Combine(lib.UpscaledLibraryPath!, canonicalRelative);
        string candidateRelative = Path.Combine(candidateDirectory, "Nested", "Ch1.cbz");
        string candidateFull = Path.Combine(lib.UpscaledLibraryPath!, candidateRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalFull)!);
        Directory.CreateDirectory(Path.GetDirectoryName(candidateFull)!);
        await File.WriteAllTextAsync(originalFull, "orig", ct);
        await File.WriteAllTextAsync(candidateFull, "conflicting up", ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        lib.MangaSeries.Add(otherManga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        StubPagesEqualOnlyFor(
            originalFull,
            candidateFull,
            resultForExpectedPair: true,
            resultForOtherPairs: false
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
                Task.FromResult(
                    string.Equals(
                        NormalizePath(ci.Arg<string>()),
                        NormalizePath(candidateFull),
                        StringComparison.Ordinal
                    )
                        ? new ExtractedMetadata(candidateMetadataSeries, "Chapter 1", "1")
                        : new ExtractedMetadata("New Title", "Chapter 1", "1")
                )
            );
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(candidateFull));
        Assert.Equal("conflicting up", await File.ReadAllTextAsync(candidateFull, ct));
        Assert.False(File.Exists(canonicalUpscaledFull));
        Assert.True(File.Exists(originalFull));
        Assert.Equal("orig", await File.ReadAllTextAsync(originalFull, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(canonicalRelative, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("ownership conflicts", StringComparison.Ordinal)
        );
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PagesEqualSafeAsync_PhysicalAliasPaths_RefusesComparisonAndReturnsFalse()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string realPath = Path.GetFullPath(Path.Combine(temp, "Series", "Ch1.cbz"));
            Directory.CreateDirectory(Path.GetDirectoryName(realPath)!);
            await File.WriteAllTextAsync(realPath, "archive bytes", ct);
            string aliasPath = Path.Combine(Path.GetDirectoryName(realPath)!, "Alias.cbz");
            Assert.SkipWhen(
                !TryCreateLink(() => File.CreateSymbolicLink(aliasPath, realPath)),
                "Symbolic links are not supported in this environment."
            );

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            LibraryIntegrityChecker checker = CreateChecker(ctx);

            bool result = await checker.PagesEqualSafeAsync(realPath, aliasPath);

            Assert.False(result);
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("", false)]
    [InlineData("", true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Chapter_NullOrEmptyUpscaledPath_HandlesWithoutMovingOrDeleting(
        string? upscaledPathValue,
        bool isUpscaled
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = upscaledPathValue,
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        string relative = Path.Combine("Series", "Ch1.cbz");
        string originalPath = Path.Combine(lib.NotUpscaledLibraryPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "orig bytes", ct);
        string externalUpscaledPath = Path.Combine(temp, "up-external", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(externalUpscaledPath)!);
        await File.WriteAllTextAsync(externalUpscaledPath, "up bytes", ct);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = relative,
            Manga = manga,
            IsUpscaled = isUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.Equal(isUpscaled, changed);
        Assert.True(File.Exists(originalPath));
        Assert.Equal("orig bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.True(File.Exists(externalUpscaledPath));
        Assert.Equal("up bytes", await File.ReadAllTextAsync(externalUpscaledPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(relative, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("", false)]
    [InlineData("", true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Manga_NullOrEmptyUpscaledPath_HandlesWithoutMovingOrDeleting(
        string? upscaledPathValue,
        bool isUpscaled
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = upscaledPathValue,
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        string relative = Path.Combine("Series", "Ch1.cbz");
        string originalPath = Path.Combine(lib.NotUpscaledLibraryPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "orig bytes", ct);
        string externalUpscaledPath = Path.Combine(temp, "up-external", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(externalUpscaledPath)!);
        await File.WriteAllTextAsync(externalUpscaledPath, "up bytes", ct);

        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = relative,
            Manga = manga,
            IsUpscaled = isUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(manga, ct);

        Assert.Equal(isUpscaled, changed);
        Assert.True(File.Exists(originalPath));
        Assert.Equal("orig bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.True(File.Exists(externalUpscaledPath));
        Assert.Equal("up bytes", await File.ReadAllTextAsync(externalUpscaledPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(relative, reloaded.RelativePath);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalSearchRootMissing_PreservesRowAndUpscaledArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(upscaledRoot);
            // The not-upscaled library root is deliberately absent: the original search cannot run
            // and must not be interpreted as the original being missing.
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(
                upscaledPath,
                ("001.png", Encoding.UTF8.GetBytes("upscaled page")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
            Assert.NotNull(reloaded);
            Assert.Equal(relative, reloaded!.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(upscaledPath));
            Assert.True(await BytesUnchangedAsync(upscaledPath, upscaledBytes, ct));
            AssertReadableCbz(upscaledPath, "upscaled page", "Series");
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("not-upscaled library root", StringComparison.Ordinal)
                && entry.Message.Contains("missing or inaccessible", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing", StringComparison.Ordinal)
            );
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
            await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
            _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalEnumerationThrows_TreatsAsUnverifiedAndPreserves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "POSIX directory permissions are required to make directory enumeration fail."
        );
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        string blockedDirectory = Path.Combine(notRoot, "Blocked");
        Directory.CreateDirectory(blockedDirectory);
        string upscaledPath = Path.Combine(upscaledRoot, "Blocked", "Ch1.cbz");
        UnixFileMode originalMode = File.GetUnixFileMode(blockedDirectory);
        try
        {
            string blockedOriginalPath = Path.Combine(blockedDirectory, "Ch1.cbz");
            await File.WriteAllTextAsync(blockedOriginalPath, "hidden original bytes", ct);
            File.SetUnixFileMode(blockedDirectory, UnixFileMode.None);

            bool enumerationFails = false;
            try
            {
                _ = Directory.EnumerateFiles(notRoot, "*", SearchOption.AllDirectories).ToList();
            }
            catch (UnauthorizedAccessException)
            {
                enumerationFails = true;
            }
            catch (IOException)
            {
                enumerationFails = true;
            }

            Assert.SkipWhen(
                !enumerationFails,
                "This account can still enumerate a mode-000 directory (for example when running as root); the partial-search path cannot be exercised."
            );

            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Blocked", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(
                upscaledPath,
                ("001.png", Encoding.UTF8.GetBytes("upscaled page")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
            Assert.NotNull(reloaded);
            Assert.Equal(relative, reloaded!.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(upscaledPath));
            Assert.True(await BytesUnchangedAsync(upscaledPath, upscaledBytes, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Could not complete recursive search",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains("unverified", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("could not be completed", StringComparison.Ordinal)
                && entry.Message.Contains("unverified", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing", StringComparison.Ordinal)
            );
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
            await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
            _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());

            File.SetUnixFileMode(blockedDirectory, originalMode);
            Assert.True(File.Exists(blockedOriginalPath));
            Assert.Equal(
                "hidden original bytes",
                await File.ReadAllTextAsync(blockedOriginalPath, ct)
            );
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(blockedDirectory, originalMode);
                }
                catch
                {
                    // Best-effort restore; the temp directory may already be gone.
                }
            }

            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalSearchIncomplete_DoesNotAdoptCandidateAndPreservesRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "POSIX directory permissions are required to make directory enumeration fail."
        );
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        string blockedDirectory = Path.Combine(notRoot, "Blocked");
        Directory.CreateDirectory(blockedDirectory);
        UnixFileMode originalMode = File.GetUnixFileMode(blockedDirectory);
        try
        {
            File.SetUnixFileMode(blockedDirectory, UnixFileMode.None);
            bool enumerationFails = false;
            try
            {
                _ = Directory.EnumerateFiles(notRoot, "*", SearchOption.AllDirectories).ToList();
            }
            catch (UnauthorizedAccessException)
            {
                enumerationFails = true;
            }
            catch (IOException)
            {
                enumerationFails = true;
            }

            Assert.SkipWhen(
                !enumerationFails,
                "This account can still enumerate a mode-000 directory (for example when running as root); the partial-search path cannot be exercised."
            );

            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = oldRelative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            string candidatePath = Path.Combine(notRoot, "Series", "Ch1.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(candidatePath)!);
            await File.WriteAllTextAsync(candidatePath, "candidate bytes", ct);
            string upscaledPath = Path.Combine(upscaledRoot, oldRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(oldRelative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(candidatePath));
            Assert.Equal("candidate bytes", await File.ReadAllTextAsync(candidatePath, ct));
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("could not be completed", StringComparison.Ordinal)
                && entry.Message.Contains("unverified", StringComparison.Ordinal)
            );
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
            await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
            _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(blockedDirectory, originalMode);
                }
                catch
                {
                    // Best-effort restore; the temp directory may already be gone.
                }
            }

            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_NestedUpscaledRootUnderNotUpscaledRoot_ProcessesNormally()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "lib");
            string upscaledRoot = Path.Combine(notRoot, "upscaled");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(
                originalPath,
                ("001.png", Encoding.UTF8.GetBytes("original page")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            CreateCbz(
                upscaledPath,
                ("001.png", Encoding.UTF8.GetBytes("upscaled page")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            _metadata
                .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
                .Returns(Task.FromResult(true));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool libraryChanged = await checker.CheckIntegrity(lib, ct);
            bool chapterChanged = await checker.CheckIntegrity(chapter, ct);

            Assert.False(libraryChanged);
            Assert.False(chapterChanged);
            Assert.True(File.Exists(originalPath));
            Assert.True(await BytesUnchangedAsync(originalPath, originalBytes, ct));
            AssertReadableCbz(originalPath, "original page", "Series");
            Assert.True(File.Exists(upscaledPath));
            Assert.True(await BytesUnchangedAsync(upscaledPath, upscaledBytes, ct));
            AssertReadableCbz(upscaledPath, "upscaled page", "Series");
            Assert.True(ArchiveFileSafety.IsDefinitelyDistinctEntry(originalPath, upscaledPath));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            await _metadata.Received().PagesEqualAsync(originalPath, upscaledPath);
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
            await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
            _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("Refusing", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_NestedUpscaledRoot_EscapedOutsideUpscaledRoot_StillRefusedAsAlias()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require privileges on Windows."
        );
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "lib");
        string upscaledRoot = Path.Combine(notRoot, "upscaled");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string relative = Path.Combine("Series", "Ch1.cbz");
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = relative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string originalPath = Path.Combine(notRoot, relative);
        string otherDirectory = Path.Combine(notRoot, "OtherDir");
        string otherOriginalPath = Path.Combine(otherDirectory, "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(otherDirectory);
        await File.WriteAllTextAsync(originalPath, "series original bytes", ct);
        await File.WriteAllTextAsync(otherOriginalPath, "other original bytes", ct);

        string upscaledSeriesLink = Path.Combine(upscaledRoot, "Series");
        Assert.SkipWhen(
            !TryCreateLink(() => Directory.CreateSymbolicLink(upscaledSeriesLink, otherDirectory)),
            "Symbolic links are not supported in this environment."
        );
        string upscaledAliasPath = Path.Combine(upscaledSeriesLink, "Ch1.cbz");
        Assert.True(File.Exists(upscaledAliasPath));

        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(true));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(File.Exists(originalPath));
        Assert.Equal("series original bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.True(File.Exists(otherOriginalPath));
        Assert.Equal("other original bytes", await File.ReadAllTextAsync(otherOriginalPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(relative, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "Refusing to verify upscaled chapter",
                StringComparison.Ordinal
            )
        );
        await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>());
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_EqualConfiguredRoots_RefusesAllEntryPointsWithoutMutating()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string root = Path.Combine(temp, "lib");
            Directory.CreateDirectory(root);
            var profile = new UpscalerProfile
            {
                Name = "P",
                UpscalerMethod = UpscalerMethod.MangaJaNai,
                CompressionFormat = CompressionFormat.Avif,
                Quality = 50,
                ScalingFactor = ScaleFactor.TwoX,
            };
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = root,
                UpscaledLibraryPath = root,
                UpscalerProfile = profile,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            ctx.UpscalerProfiles.Add(profile);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            CreateCbz(
                originalPath,
                ("001.png", Encoding.UTF8.GetBytes("original page")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);

            _metadata
                .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
                .Returns(Task.FromResult(false));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Ch1", null)));
            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string>(), Arg.Any<string>())
                .Returns(ci => new PageDifferenceResult([], ["Extra.png"]));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool libraryChanged = await checker.CheckIntegrity(lib, ct);
            bool mangaChanged = await checker.CheckIntegrity(manga, ct);
            bool chapterChanged = await checker.CheckIntegrity(chapter, ct);

            Assert.False(libraryChanged);
            Assert.False(mangaChanged);
            Assert.True(chapterChanged);
            Assert.True(File.Exists(originalPath));
            Assert.True(await BytesUnchangedAsync(originalPath, originalBytes, ct));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Error
                && entry.Message.Contains(
                    "Refusing to check integrity of library",
                    StringComparison.Ordinal
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Error
                && entry.Message.Contains(
                    "Refusing to check integrity of manga",
                    StringComparison.Ordinal
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Error
                && entry.Message.Contains(
                    "Refusing to check integrity of chapter",
                    StringComparison.Ordinal
                )
            );
            await _metadata.DidNotReceive().GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>());
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>());
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
            await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
            await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<UpscaleTask>(default!);
            _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_SymlinkAliasedUpscaledRoot_RefusesWithoutMutating()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require privileges on Windows."
        );
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        Directory.CreateDirectory(notRoot);
        Assert.SkipWhen(
            !TryCreateLink(() => Directory.CreateSymbolicLink(upscaledRoot, notRoot)),
            "Symbolic links are not supported in this environment."
        );

        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string relative = Path.Combine("Series", "Ch1.cbz");
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = relative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        string originalPath = Path.Combine(notRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "original bytes", ct);

        _metadata
            .PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(true));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Ch1", null)));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => { });
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

        bool libraryChanged = await checker.CheckIntegrity(lib, ct);
        bool chapterChanged = await checker.CheckIntegrity(chapter, ct);

        Assert.False(libraryChanged);
        Assert.True(chapterChanged);
        Assert.Equal("original bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.True(File.Exists(originalPath));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(relative, reloaded.RelativePath);
        Assert.True(reloaded.IsUpscaled);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains("Refusing to check integrity", StringComparison.Ordinal)
        );
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("aliased", StringComparison.Ordinal)
        );
        await _metadata.DidNotReceive().GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>());
        await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string>(), Arg.Any<string>());
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
        _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_WhitespaceUpscaledPath_StillChecksOriginalsAndCorrectsMetadata()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            Directory.CreateDirectory(notRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = "   ",
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original bytes", ct);
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            Assert.True(File.Exists(originalPath));
            Assert.Equal("original bytes", await File.ReadAllTextAsync(originalPath, ct));
            await _metadata
                .Received(1)
                .WriteComicInfoAsync(
                    originalPath,
                    Arg.Is<ExtractedMetadata>(m => m.Series == "Series")
                );
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            _fileSystem.DidNotReceiveWithAnyArgs().Move(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_LibraryAndManga_UnavailableRootPreservesRowsAndFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "missing-orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool libraryChanged = await checker.CheckIntegrity(lib, ct);
            bool mangaChanged = await checker.CheckIntegrity(manga, ct);
            bool chapterChanged = await checker.CheckIntegrity(chapter, ct);

            Assert.False(libraryChanged);
            Assert.False(mangaChanged);
            Assert.True(chapterChanged);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.DoesNotContain(
                Directory.GetFileSystemEntries(upscaledRoot, "*", SearchOption.AllDirectories),
                entry =>
                    Path.GetFileName(entry)
                        .StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("not-upscaled library root", StringComparison.Ordinal)
                && entry.Message.Contains("missing or inaccessible", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("unavailable", StringComparison.Ordinal)
            );
            await _metadata.DidNotReceive().GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>());
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ReadOnlyOriginalRoot_ScanWritesNoProbeMarkerAndDiagnosesReadOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "POSIX directory permissions are required to make the root read-only."
        );
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string? notRoot = null;
        UnixFileMode originalMode = UnixFileMode.None;
        bool modeChanged = false;
        try
        {
            notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original bytes", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });

            if (!OperatingSystem.IsWindows())
            {
                originalMode = File.GetUnixFileMode(notRoot);
                File.SetUnixFileMode(
                    notRoot,
                    UnixFileMode.UserRead
                        | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead
                        | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead
                        | UnixFileMode.OtherExecute
                );
                modeChanged = true;
            }

            string probePath = Path.Combine(notRoot, $".write-probe-{Guid.NewGuid():N}.tmp");
            bool couldWriteProbe = false;
            try
            {
                await File.WriteAllTextAsync(probePath, string.Empty, ct);
                couldWriteProbe = true;
                File.Delete(probePath);
            }
            catch
            {
                // Expected: the directory is read-only for this account.
            }

            Assert.SkipWhen(
                couldWriteProbe,
                "This account can still write into the read-only root (for example when running as root); the read-only scan path cannot be exercised."
            );

            int entriesBefore = Directory
                .GetFileSystemEntries(notRoot, "*", SearchOption.AllDirectories)
                .Length;
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            Assert.True(File.Exists(originalPath));
            Assert.Equal("original bytes", await File.ReadAllTextAsync(originalPath, ct));
            Assert.Equal(
                entriesBefore,
                Directory.GetFileSystemEntries(notRoot, "*", SearchOption.AllDirectories).Length
            );
            Assert.DoesNotContain(
                Directory.GetFileSystemEntries(notRoot, "*", SearchOption.AllDirectories),
                entry =>
                    Path.GetFileName(entry)
                        .StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("could not probe", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "reporting the chapter as invalid",
                    StringComparison.Ordinal
                )
            );
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        }
        finally
        {
            if (modeChanged && notRoot is not null && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(notRoot, originalMode);
            }

            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_AlternateUpscaleMoveFails_PreservesRowAndArchiveAndSchedulesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
            string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
            string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, canonicalRelative);
            string oldUpscaledPath = Path.Combine(upscaledRoot, oldRelative);
            string canonicalUpscaledPath = Path.Combine(upscaledRoot, canonicalRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "orig", ct);
            await File.WriteAllTextAsync(oldUpscaledPath, "up", ct);

            // A regular file where the canonical series directory must be created makes the
            // service move fail deterministically.
            string blockerPath = Path.Combine(upscaledRoot, "New Title");
            await File.WriteAllTextAsync(blockerPath, "blocker", ct);

            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = canonicalRelative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            StubPagesEqualOnlyFor(
                originalPath,
                oldUpscaledPath,
                resultForExpectedPair: true,
                resultForOtherPairs: false
            );
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(canonicalRelative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.True(File.Exists(oldUpscaledPath));
            Assert.Equal("up", await File.ReadAllTextAsync(oldUpscaledPath, ct));
            Assert.True(File.Exists(originalPath));
            Assert.Equal("orig", await File.ReadAllTextAsync(originalPath, ct));
            Assert.True(File.Exists(blockerPath));
            Assert.False(File.Exists(canonicalUpscaledPath));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Failed to relocate alternate upscaled archive",
                    StringComparison.Ordinal
                )
            );
            await _taskQueue
                .Received(1)
                .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == lib.Id));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalMetadataWriteFails_PreservesArchiveAndIsNotReportedAsCorrected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original bytes", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));
            _metadata
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
                .Returns(
                    Task.FromException(new InvalidOperationException("metadata write failed"))
                );

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            Assert.True(File.Exists(originalPath));
            Assert.Equal("original bytes", await File.ReadAllTextAsync(originalPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Could not correct metadata of original chapter",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains("invalid", StringComparison.Ordinal)
            );
            // A failed correction must not be treated as a corrected archive that then proceeds
            // to upscale validation.
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
            await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UpscaledMetadataWriteFails_PreservesArchiveAndIsNotReportedAsCorrected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "orig", ct);
            await File.WriteAllTextAsync(upscaledPath, "up", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            _metadata.PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>()).Returns(true);
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(ci =>
                    Task.FromResult(
                        string.Equals(
                            NormalizePath(ci.Arg<string>()),
                            NormalizePath(upscaledPath),
                            StringComparison.Ordinal
                        )
                            ? new ExtractedMetadata("Old Title", "Chapter 1", "1")
                            : new ExtractedMetadata("Series", "Chapter 1", "1")
                    )
                );
            _metadata
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
                .Returns(
                    Task.FromException(new InvalidOperationException("metadata write failed"))
                );

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(chapter, ct);

            Assert.True(changed);
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("up", await File.ReadAllTextAsync(upscaledPath, ct));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.True(reloaded.IsUpscaled);
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Could not correct metadata of upscaled chapter",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Level == LogLevel.Information
                && entry.Message.Contains("Marking chapter as upscaled", StringComparison.Ordinal)
            );
            await _taskQueue.DidNotReceiveWithAnyArgs().EnqueueAsync<RepairUpscaleTask>(default!);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanInduction_InvalidatesOriginalIndexAfterCreatingChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require privileges on Windows."
        );
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string? upscaledTemp = null;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            upscaledTemp = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledTemp);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledTemp,
            };
            var manga = new Manga { PrimaryTitle = "New Title", Library = lib };
            ctx.Libraries.Add(lib);
            ctx.MangaSeries.Add(manga);
            await ctx.SaveChangesAsync(ct);

            string relativeA = Path.Combine("Old Title", "ChA.cbz");
            string relativeB = Path.Combine("Old Title", "ChB.cbz");
            string sourceA = Path.Combine(notRoot, relativeA);
            string sourceB = Path.Combine(notRoot, relativeB);
            string canonicalA = Path.Combine(notRoot, "New Title", "ChA.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(sourceA)!);
            await File.WriteAllTextAsync(sourceA, "A original", ct);
            await File.WriteAllTextAsync(sourceB, "B original", ct);

            string aliasUpscaledSource = Path.Combine(upscaledTemp, relativeB);
            Directory.CreateDirectory(Path.GetDirectoryName(aliasUpscaledSource)!);
            Assert.SkipWhen(
                !TryCreateLink(() => File.CreateSymbolicLink(aliasUpscaledSource, canonicalA)),
                "Symbolic links are not supported in this environment."
            );

            var foundA = new FoundChapter(
                "ChA.cbz",
                relativeA,
                ChapterStorageType.Cbz,
                new ExtractedMetadata("New Title", "Chapter A", "A")
            );
            var foundB = new FoundChapter(
                "ChB.cbz",
                relativeB,
                ChapterStorageType.Cbz,
                new ExtractedMetadata("New Title", "Chapter B", "B")
            );
            var foundBUpscaled = new FoundChapter(
                "ChB.cbz",
                relativeB,
                ChapterStorageType.Cbz,
                new ExtractedMetadata("New Title", "Chapter B", "B")
            );
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(new[] { foundA, foundB }.ToAsyncEnumerable());
            _chapterRecognition
                .FindAllChaptersAt(upscaledTemp, null, Arg.Any<CancellationToken>())
                .Returns(new[] { foundBUpscaled }.ToAsyncEnumerable());
            _metadata.PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>()).Returns(true);
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(lib, ct);

            Assert.True(changed);
            List<Chapter> chapters = await ctx.Chapters.AsNoTracking().ToListAsync(ct);
            Assert.Equal(2, chapters.Count);
            Assert.All(chapters, chapter => Assert.False(chapter.IsUpscaled));
            string canonicalB = Path.Combine(notRoot, "New Title", "ChB.cbz");
            Assert.True(File.Exists(canonicalA));
            Assert.Equal("A original", await File.ReadAllTextAsync(canonicalA, ct));
            Assert.True(File.Exists(canonicalB));
            Assert.Equal("B original", await File.ReadAllTextAsync(canonicalB, ct));
            Assert.True(File.Exists(aliasUpscaledSource));
            Assert.Equal("A original", await File.ReadAllTextAsync(aliasUpscaledSource, ct));
            Assert.False(
                File.Exists(Path.Combine(upscaledTemp, "New Title", "ChB.cbz")),
                "The symlinked upscaled archive must not be adopted as a new chapter's upscale."
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "existing chapter original path",
                    StringComparison.OrdinalIgnoreCase
                )
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OriginalRelocationTargetSymlinkAliasesOtherChapterOriginal_PreservesAllFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require privileges on Windows."
        );
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var mangaA = new Manga { PrimaryTitle = "New Title", Library = lib };
            var mangaB = new Manga { PrimaryTitle = "Series B", Library = lib };
            string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
            string bRelative = Path.Combine("Series B", "Ch1.cbz");
            string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
            var chapterA = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = oldRelative,
                Manga = mangaA,
                IsUpscaled = false,
            };
            var chapterB = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = bRelative,
                Manga = mangaB,
                IsUpscaled = false,
            };
            mangaA.Chapters.Add(chapterA);
            mangaB.Chapters.Add(chapterB);
            lib.MangaSeries.Add(mangaA);
            lib.MangaSeries.Add(mangaB);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            string oldPath = Path.Combine(notRoot, oldRelative);
            string bOriginalPath = Path.Combine(notRoot, bRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(bOriginalPath)!);
            await File.WriteAllTextAsync(oldPath, "shared original bytes", ct);
            await File.WriteAllTextAsync(bOriginalPath, "shared original bytes", ct);

            string canonicalTarget = Path.Combine(notRoot, canonicalRelative);
            Assert.SkipWhen(
                !TryCreateLink(() =>
                    Directory.CreateSymbolicLink(
                        Path.GetDirectoryName(canonicalTarget)!,
                        Path.GetDirectoryName(bOriginalPath)!
                    )
                ),
                "Symbolic links are not supported in this environment."
            );
            Assert.True(File.Exists(canonicalTarget));

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(chapterA, ct);

            Assert.False(changed);
            Assert.True(File.Exists(oldPath));
            Assert.Equal("shared original bytes", await File.ReadAllTextAsync(oldPath, ct));
            Assert.True(File.Exists(bOriginalPath));
            Assert.Equal("shared original bytes", await File.ReadAllTextAsync(bOriginalPath, ct));
            Assert.True(File.Exists(canonicalTarget));
            var reloadedA = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapterA.Id, ct);
            Assert.Equal(oldRelative, reloadedA.RelativePath);
            var reloadedB = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapterB.Id, ct);
            Assert.Equal(bRelative, reloadedB.RelativePath);
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Could not delete duplicate original chapter file at old path",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OriginalArchiveIndex_StaleOrIncompleteIndex_RefusesMutations()
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string originalPath = Path.Combine(temp, "orig", "Series", "Ch1.cbz");
            string upscaledPath = Path.Combine(temp, "up", "Series", "Ch1.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            File.WriteAllText(originalPath, "orig");
            File.WriteAllText(upscaledPath, "up");
            var logger = new CapturingLogger<LibraryIntegrityChecker>();

            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                [new OriginalArchiveEntry(1, originalPath)],
                libraryRoots: [temp]
            );
            Assert.Equal(
                ArchiveMutationDecision.Proceed,
                index.Evaluate(upscaledPath, 2, false, logger).Action
            );

            index.Invalidate();
            ArchiveDecision staleDecision = index.Evaluate(upscaledPath, 2, false, logger);
            Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
            Assert.Contains("stale", staleDecision.Reason, StringComparison.OrdinalIgnoreCase);

            OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
                [new OriginalArchiveEntry(1, originalPath)],
                isComplete: false,
                failureReason: "database unavailable",
                libraryRoots: [temp]
            );
            ArchiveDecision incompleteDecision = incomplete.Evaluate(
                upscaledPath,
                2,
                false,
                logger
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, incompleteDecision.Action);
            Assert.Contains(
                "incomplete",
                incompleteDecision.Reason,
                StringComparison.OrdinalIgnoreCase
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CleanupEmptyDirectoriesUpward_PreservesDeleteQuarantineArtifactAndLogs()
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string root = Path.Combine(temp, "lib");
            string directory = Path.Combine(root, "Series");
            Directory.CreateDirectory(directory);
            string quarantine = Path.Combine(
                directory,
                $"{TempSiblingPath.DeleteQuarantinePrefix}{Guid.NewGuid():N}.tmp"
            );
            File.WriteAllText(quarantine, "quarantined duplicate bytes");
            var logger = new CapturingLogger<LibraryIntegrityChecker>();

            LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(quarantine, root, logger);

            Assert.True(File.Exists(quarantine));
            Assert.Equal("quarantined duplicate bytes", File.ReadAllText(quarantine));
            Assert.True(Directory.Exists(directory));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "quarantined duplicate artifact",
                    StringComparison.Ordinal
                )
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_SurfacesPreservedSafetyArtifactsWithoutMutating()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "orig", ct);
            await File.WriteAllTextAsync(upscaledPath, "up", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            string artifactDirectory = Path.GetDirectoryName(upscaledPath)!;
            string staged = Path.Combine(
                artifactDirectory,
                $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}.cbz"
            );
            string backup = Path.Combine(
                artifactDirectory,
                $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}.cbz"
            );
            string quarantine = Path.Combine(
                artifactDirectory,
                $"{TempSiblingPath.DeleteQuarantinePrefix}{Guid.NewGuid():N}.tmp"
            );
            string staleProbe = Path.Combine(
                artifactDirectory,
                $"{TempSiblingPath.RootAliasProbePrefix}{Guid.NewGuid():N}.tmp"
            );
            await File.WriteAllTextAsync(staged, "staged bytes", ct);
            await File.WriteAllTextAsync(backup, "backup bytes", ct);
            await File.WriteAllTextAsync(quarantine, "quarantine bytes", ct);
            await File.WriteAllTextAsync(staleProbe, "stale probe", ct);
            DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
            File.SetLastWriteTimeUtc(staged, old);
            File.SetLastWriteTimeUtc(backup, old);
            File.SetLastWriteTimeUtc(quarantine, old);
            File.SetLastWriteTimeUtc(staleProbe, old);

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(lib, ct);

            Assert.False(changed);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.Equal("staged bytes", await File.ReadAllTextAsync(staged, ct));
            Assert.Equal("backup bytes", await File.ReadAllTextAsync(backup, ct));
            Assert.Equal("quarantine bytes", await File.ReadAllTextAsync(quarantine, ct));
            Assert.Equal("stale probe", await File.ReadAllTextAsync(staleProbe, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(staged, StringComparison.Ordinal)
                && entry.Message.Contains("staged publish archive", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(backup, StringComparison.Ordinal)
                && entry.Message.Contains("backup archive", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(quarantine, StringComparison.Ordinal)
                && entry.Message.Contains(
                    "quarantined duplicate/recovery file",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_WithRealRecognition_IgnoresPreservedSafetyArtifacts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            byte[] page = [1, 2, 3];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            CreateCbz(originalPath, ("ComicInfo.xml", comicInfo), ("001.png", page));
            CreateCbz(upscaledPath, ("ComicInfo.xml", comicInfo), ("001.png", page));
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            string artifactDirectory = Path.GetDirectoryName(originalPath)!;
            string backup = Path.Combine(
                artifactDirectory,
                $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}.cbz"
            );
            string staged = Path.Combine(
                Path.GetDirectoryName(upscaledPath)!,
                $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}.cbz"
            );
            byte[] artifactComicInfo = Encoding.UTF8.GetBytes(
                "<ComicInfo><Series>Series</Series><Title>Artifact</Title><Number>2</Number></ComicInfo>"
            );
            CreateCbz(backup, ("ComicInfo.xml", artifactComicInfo), ("001.png", page));
            CreateCbz(staged, ("ComicInfo.xml", artifactComicInfo), ("001.png", page));
            byte[] backupBytes = await File.ReadAllBytesAsync(backup, ct);
            byte[] stagedBytes = await File.ReadAllBytesAsync(staged, ct);

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });

            var recognition = new ChapterInIngestRecognitionService(
                new MetadataHandlingService(
                    NullLogger<MetadataHandlingService>.Instance,
                    new GenericFileSystem()
                ),
                Substitute.For<ILibraryFilteringService>(),
                NullLogger<ChapterInIngestRecognitionService>.Instance
            );
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                chapterRecognition: recognition
            );

            bool changed = await checker.CheckIntegrity(lib, ct);

            Assert.False(changed);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("Ch1.cbz", reloaded.FileName);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.True(File.Exists(backup));
            Assert.True(File.Exists(staged));
            Assert.Equal(backupBytes, await File.ReadAllBytesAsync(backup, ct));
            Assert.Equal(stagedBytes, await File.ReadAllBytesAsync(staged, ct));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(backup, StringComparison.Ordinal)
                && entry.Message.Contains("backup archive", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(staged, StringComparison.Ordinal)
                && entry.Message.Contains("staged publish archive", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_WithRealRecognition_RemovesBrokenLegacyPartialArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            CreateCbz(originalPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            CreateCbz(upscaledPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            // Truncated legacy pre-#536 staging file next to the canonical upscaled chapter:
            // opening it would log InvalidDataException / "Failed to process file".
            string legacyPartial = Path.Combine(
                Path.GetDirectoryName(upscaledPath)!,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] legacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(legacyPartial, legacyBytes, ct);

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });

            var recognition = new ChapterInIngestRecognitionService(
                new MetadataHandlingService(
                    NullLogger<MetadataHandlingService>.Instance,
                    new GenericFileSystem()
                ),
                Substitute.For<ILibraryFilteringService>(),
                NullLogger<ChapterInIngestRecognitionService>.Instance
            );
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                chapterRecognition: recognition
            );

            bool changed = await checker.CheckIntegrity(lib, ct);

            Assert.True(changed);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("Ch1.cbz", reloaded.FileName);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.False(File.Exists(legacyPartial));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(legacyPartial, StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Information
                && entry.Message.Contains(legacyPartial, StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckForOrphanedFiles_LegacyPartialArchive_IsIgnoredAndSurfacedWithoutAdoptionOrDeletion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string legacyFileName = "Chapter 1.part-39118daa238c46e1a56fd368d89d1a76.cbz";
            string legacyRelative = Path.Combine("Series", legacyFileName);
            string legacyPath = Path.Combine(notRoot, legacyRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
            byte[] legacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(legacyPath, legacyBytes, ct);

            // Recognition handing the file over simulates a path that bypasses the name filter;
            // the orphan scan must still reject it as a safety artifact.
            FoundChapter[] found =
            [
                new FoundChapter(
                    legacyFileName,
                    legacyRelative,
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Series", "Chapter 1", null)
                ),
            ];
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(found.ToAsyncEnumerable());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(Array.Empty<FoundChapter>().ToAsyncEnumerable());
            _upscalerJsonHandling
                .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            LibraryScanCache scanCache = CreateScanCache();

            bool changed = await InvokeCheckForOrphanedFilesAsync(checker, library, scanCache, ct);

            Assert.False(changed);
            Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(legacyPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                && entry.Message.Contains("legacy", StringComparison.Ordinal)
                && entry.Message.Contains("left untouched", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);

            bool secondChanged = await InvokeCheckForOrphanedFilesAsync(
                checker,
                library,
                scanCache,
                ct
            );

            Assert.False(secondChanged);
            Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(legacyPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, ct));
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_BrokenLegacyPartialsInBothRoots_WithUsableCanonicalSiblings_AreDeleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            string notRelative = Path.Combine("Series", "Ch1.cbz");
            string upRelative = Path.Combine("Series", "Ch1.cbz");
            string notCanonical = Path.Combine(notRoot, notRelative);
            string upCanonical = Path.Combine(upscaledRoot, upRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(notCanonical)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upCanonical)!);
            CreateCbz(notCanonical, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            CreateCbz(upCanonical, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            byte[] notCanonicalBytes = await File.ReadAllBytesAsync(notCanonical, ct);
            byte[] upCanonicalBytes = await File.ReadAllBytesAsync(upCanonical, ct);

            string notLegacy = Path.Combine(
                Path.GetDirectoryName(notCanonical)!,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            string upLegacy = Path.Combine(
                Path.GetDirectoryName(upCanonical)!,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] brokenBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(notLegacy, brokenBytes, ct);
            await File.WriteAllBytesAsync(upLegacy, brokenBytes, ct);

            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.False(File.Exists(notLegacy));
            Assert.False(File.Exists(upLegacy));
            Assert.Equal(notCanonicalBytes, await File.ReadAllBytesAsync(notCanonical, ct));
            Assert.Equal(upCanonicalBytes, await File.ReadAllBytesAsync(upCanonical, ct));
            Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && (
                    entry.Message.Contains(notLegacy, StringComparison.Ordinal)
                    || entry.Message.Contains(upLegacy, StringComparison.Ordinal)
                )
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_BrokenLegacyPartialWithoutCanonicalSibling_IsPreservedAndWarnedOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        ConcurrentBag<string> probes = [];
        ConcurrentBag<string>? previousHook = InternalTestSeams.MutationProbeLog;
        InternalTestSeams.MutationProbeLog = probes;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string legacyDirectory = Path.Combine(notRoot, "Series");
            Directory.CreateDirectory(legacyDirectory);
            string legacyPath = Path.Combine(
                legacyDirectory,
                "Chapter 1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] legacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(legacyPath, legacyBytes, ct);

            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.True(File.Exists(legacyPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, ct));
            Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
            Assert.Empty(probes);
            AssertNoRootProbeMarkers(notRoot, upscaledRoot);
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                && entry.Message.Contains("legacy", StringComparison.Ordinal)
                && entry.Message.Contains("left untouched", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            InternalTestSeams.MutationProbeLog = previousHook;
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_DeletedLegacyPartial_PreservedLegacyPartialIsWarnedExactlyOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string seriesDirectory = Path.Combine(notRoot, "Series");
            Directory.CreateDirectory(seriesDirectory);
            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            string canonicalPath = Path.Combine(seriesDirectory, "Ch1.cbz");
            CreateCbz(canonicalPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            byte[] canonicalBytes = await File.ReadAllBytesAsync(canonicalPath, ct);

            string deletableLegacy = Path.Combine(
                seriesDirectory,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            string preservedLegacy = Path.Combine(
                seriesDirectory,
                "Ch2.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] brokenBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(deletableLegacy, brokenBytes, ct);
            await File.WriteAllBytesAsync(preservedLegacy, brokenBytes, ct);

            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.False(File.Exists(deletableLegacy));
            Assert.True(File.Exists(preservedLegacy));
            Assert.Equal(brokenBytes, await File.ReadAllBytesAsync(preservedLegacy, ct));
            Assert.Equal(canonicalBytes, await File.ReadAllBytesAsync(canonicalPath, ct));
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(preservedLegacy, StringComparison.Ordinal)
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(deletableLegacy, StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("zero-length")]
    [InlineData("corrupt")]
    [InlineData("no-usable-pages")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_BrokenLegacyPartialWithUnusableCanonicalSibling_IsPreservedAndWarned(
        string canonicalKind
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string seriesDirectory = Path.Combine(notRoot, "Series");
            Directory.CreateDirectory(seriesDirectory);
            string canonicalPath = Path.Combine(seriesDirectory, "Ch1.cbz");
            switch (canonicalKind)
            {
                case "zero-length":
                    await File.WriteAllBytesAsync(canonicalPath, [], ct);
                    break;
                case "corrupt":
                    await File.WriteAllBytesAsync(
                        canonicalPath,
                        [0x50, 0x4B, 0x03, 0x04, 0x00],
                        ct
                    );
                    break;
                case "no-usable-pages":
                    CreateCbz(
                        canonicalPath,
                        ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
                    );
                    break;
            }

            byte[] canonicalBytesBefore = File.Exists(canonicalPath)
                ? await File.ReadAllBytesAsync(canonicalPath, ct)
                : [];
            string legacyPath = Path.Combine(
                seriesDirectory,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] legacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(legacyPath, legacyBytes, ct);

            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.True(File.Exists(legacyPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, ct));
            if (canonicalKind == "missing")
            {
                Assert.False(File.Exists(canonicalPath));
            }
            else
            {
                Assert.Equal(canonicalBytesBefore, await File.ReadAllBytesAsync(canonicalPath, ct));
            }

            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                && entry.Message.Contains("left untouched", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("with-page")]
    [InlineData("without-pages")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_OpenableLegacyPartialZip_IsPreservedAndNotAdopted(
        string partialContentKind
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string seriesDirectory = Path.Combine(notRoot, "Series");
            Directory.CreateDirectory(seriesDirectory);
            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            string canonicalPath = Path.Combine(seriesDirectory, "Ch1.cbz");
            CreateCbz(canonicalPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            byte[] canonicalBytes = await File.ReadAllBytesAsync(canonicalPath, ct);

            string legacyPath = Path.Combine(
                seriesDirectory,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            if (partialContentKind == "with-page")
            {
                CreateCbz(legacyPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            }
            else
            {
                CreateCbz(legacyPath, ("ComicInfo.xml", comicInfo));
            }

            byte[] legacyBytes = await File.ReadAllBytesAsync(legacyPath, ct);
            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.True(File.Exists(legacyPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, ct));
            Assert.Equal(canonicalBytes, await File.ReadAllBytesAsync(canonicalPath, ct));
            Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_EmptyStemLegacyPartial_IsPreservedAndNeverDeleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string seriesDirectory = Path.Combine(notRoot, "Series");
            Directory.CreateDirectory(seriesDirectory);
            string legacyPath = Path.Combine(
                seriesDirectory,
                ".part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            string dotCbzPath = Path.Combine(seriesDirectory, ".cbz");
            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            CreateCbz(dotCbzPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            byte[] legacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            byte[] dotCbzBytes = await File.ReadAllBytesAsync(dotCbzPath, ct);
            await File.WriteAllBytesAsync(legacyPath, legacyBytes, ct);

            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.True(File.Exists(legacyPath));
            Assert.True(File.Exists(dotCbzPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, ct));
            Assert.Equal(dotCbzBytes, await File.ReadAllBytesAsync(dotCbzPath, ct));
            Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                && entry.Message.Contains("legacy", StringComparison.Ordinal)
                && entry.Message.Contains("left untouched", StringComparison.Ordinal)
                && entry.Message.Contains("non-empty stem", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("canonical")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_LegacyPartialSymlink_IsPreservedAndTargetUntouched(
        string symlinkKind
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string seriesDirectory = Path.Combine(notRoot, "Series");
            Directory.CreateDirectory(seriesDirectory);
            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            string canonicalPath = Path.Combine(seriesDirectory, "Ch1.cbz");
            string legacyPath = Path.Combine(
                seriesDirectory,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            string targetPath = Path.Combine(temp, "target.cbz");
            byte[] brokenBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];

            if (symlinkKind == "partial")
            {
                CreateCbz(canonicalPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
                await File.WriteAllBytesAsync(targetPath, brokenBytes, ct);
                Assert.SkipWhen(
                    !TryCreateLink(() => File.CreateSymbolicLink(legacyPath, targetPath)),
                    "Symbolic links are not supported in this environment."
                );
            }
            else
            {
                CreateCbz(targetPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
                await File.WriteAllBytesAsync(legacyPath, brokenBytes, ct);
                Assert.SkipWhen(
                    !TryCreateLink(() => File.CreateSymbolicLink(canonicalPath, targetPath)),
                    "Symbolic links are not supported in this environment."
                );
            }

            byte[] targetBytes = await File.ReadAllBytesAsync(targetPath, ct);
            byte[] canonicalBytes = File.Exists(canonicalPath)
                ? await File.ReadAllBytesAsync(canonicalPath, ct)
                : [];
            byte[] legacyBytes = File.Exists(legacyPath)
                ? await File.ReadAllBytesAsync(legacyPath, ct)
                : [];

            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.NotNull(
                new FileInfo(symlinkKind == "partial" ? legacyPath : canonicalPath).LinkTarget
            );
            Assert.True(File.Exists(legacyPath));
            Assert.True(File.Exists(canonicalPath));
            Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath, ct));
            Assert.Equal(
                symlinkKind == "partial" ? canonicalBytes : legacyBytes,
                await File.ReadAllBytesAsync(
                    symlinkKind == "partial" ? canonicalPath : legacyPath,
                    ct
                )
            );
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_LegacyPartialUnderSymlinkedSubdirectoryEscapingRoot_IsPreservedAndTargetUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            string outsideDirectory = Path.Combine(temp, "outside");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(outsideDirectory);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            string canonicalOutside = Path.Combine(outsideDirectory, "Ch1.cbz");
            CreateCbz(canonicalOutside, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            byte[] canonicalBytes = await File.ReadAllBytesAsync(canonicalOutside, ct);
            string legacyOutside = Path.Combine(
                outsideDirectory,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] legacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(legacyOutside, legacyBytes, ct);

            string linkedSeriesDirectory = Path.Combine(notRoot, "Series");
            Assert.SkipWhen(
                !TryCreateLink(() =>
                    Directory.CreateSymbolicLink(linkedSeriesDirectory, outsideDirectory)
                ),
                "Symbolic links are not supported in this environment."
            );
            string legacyPathViaLink = Path.Combine(
                linkedSeriesDirectory,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            Assert.True(File.Exists(legacyPathViaLink));

            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.True(File.Exists(legacyOutside));
            Assert.True(File.Exists(canonicalOutside));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyOutside, ct));
            Assert.Equal(canonicalBytes, await File.ReadAllBytesAsync(canonicalOutside, ct));
            Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(legacyPathViaLink, StringComparison.Ordinal)
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(legacyPathViaLink, StringComparison.Ordinal)
                && entry.Message.Contains("legacy", StringComparison.Ordinal)
                && entry.Message.Contains("left untouched", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ReadOnlyRoot_BrokenLegacyPartialWithUsableCanonicalSibling_IsPreservedAndWarned()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "POSIX directory permissions are required to make the root read-only."
        );
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        string? notRoot = null;
        UnixFileMode originalMode = UnixFileMode.None;
        bool modeChanged = false;
        try
        {
            notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string seriesDirectory = Path.Combine(notRoot, "Series");
            Directory.CreateDirectory(seriesDirectory);
            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            string canonicalPath = Path.Combine(seriesDirectory, "Ch1.cbz");
            CreateCbz(canonicalPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            byte[] canonicalBytes = await File.ReadAllBytesAsync(canonicalPath, ct);
            string legacyPath = Path.Combine(
                seriesDirectory,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] legacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(legacyPath, legacyBytes, ct);

            StubNoFoundChapters(notRoot, upscaledRoot);
            if (!OperatingSystem.IsWindows())
            {
                originalMode = File.GetUnixFileMode(notRoot);
                File.SetUnixFileMode(
                    notRoot,
                    UnixFileMode.UserRead
                        | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead
                        | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead
                        | UnixFileMode.OtherExecute
                );
                modeChanged = true;
            }

            string probePath = Path.Combine(notRoot, $".write-probe-{Guid.NewGuid():N}.tmp");
            bool couldWriteProbe = false;
            try
            {
                await File.WriteAllTextAsync(probePath, string.Empty, ct);
                couldWriteProbe = true;
                File.Delete(probePath);
            }
            catch
            {
                // Expected: the directory is read-only for this account.
            }

            Assert.SkipWhen(
                couldWriteProbe,
                "This account can still write into the read-only root (for example when running as root); the read-only cleanup refusal cannot be exercised."
            );

            int entriesBefore = Directory
                .GetFileSystemEntries(notRoot, "*", SearchOption.AllDirectories)
                .Length;
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.True(File.Exists(legacyPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, ct));
            Assert.Equal(canonicalBytes, await File.ReadAllBytesAsync(canonicalPath, ct));
            Assert.Equal(
                entriesBefore,
                Directory.GetFileSystemEntries(notRoot, "*", SearchOption.AllDirectories).Length
            );
            Assert.DoesNotContain(
                Directory.GetFileSystemEntries(upscaledRoot, "*", SearchOption.AllDirectories),
                entry =>
                    Path.GetFileName(entry)
                        .StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                && entry.Message.Contains("left untouched", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            if (modeChanged && notRoot is not null && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(notRoot, originalMode);
            }

            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_CanceledBeforeCleanup_PreservesLegacyPartialWithoutWarningsOrErrors()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string seriesDirectory = Path.Combine(notRoot, "Series");
            Directory.CreateDirectory(seriesDirectory);
            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            string canonicalPath = Path.Combine(seriesDirectory, "Ch1.cbz");
            CreateCbz(canonicalPath, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            byte[] canonicalBytes = await File.ReadAllBytesAsync(canonicalPath, ct);
            string legacyPath = Path.Combine(
                seriesDirectory,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] legacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(legacyPath, legacyBytes, ct);

            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            using var cts = new CancellationTokenSource();
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeLegacyPartialCleanup = cts.Cancel,
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                checker.CheckIntegrity(library, cts.Token)
            );

            Assert.True(File.Exists(legacyPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, ct));
            Assert.Equal(canonicalBytes, await File.ReadAllBytesAsync(canonicalPath, ct));
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                && entry.Level is LogLevel.Warning or LogLevel.Error
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_CanceledDuringLegacyPartialCleanup_PreservesRemainingCandidateAndReleasesGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string seriesDirectory = Path.Combine(notRoot, "Series");
            Directory.CreateDirectory(seriesDirectory);
            byte[] page = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
            byte[] comicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
            string canonicalCh1 = Path.Combine(seriesDirectory, "Ch1.cbz");
            string canonicalCh2 = Path.Combine(seriesDirectory, "Ch2.cbz");
            CreateCbz(canonicalCh1, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            CreateCbz(canonicalCh2, ("ComicInfo.xml", comicInfo), ("001.jpg", page));
            byte[] canonicalCh1Bytes = await File.ReadAllBytesAsync(canonicalCh1, ct);
            byte[] canonicalCh2Bytes = await File.ReadAllBytesAsync(canonicalCh2, ct);
            string legacyCh1 = Path.Combine(
                seriesDirectory,
                "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            string legacyCh2 = Path.Combine(
                seriesDirectory,
                "Ch2.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] brokenBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(legacyCh1, brokenBytes, ct);
            await File.WriteAllBytesAsync(legacyCh2, brokenBytes, ct);

            StubNoFoundChapters(notRoot, upscaledRoot);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            string? firstCandidatePath = null;
            string? secondCandidatePath = null;
            int invocationCount = 0;
            bool gateHeldDuringHook = true;
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeLegacyPartialDeletion = path =>
                {
                    gateHeldDuringHook &=
                        LibraryArchiveMutationGate.IsTracked(notRoot)
                        && LibraryArchiveMutationGate.IsTracked(upscaledRoot);
                    if (Interlocked.Increment(ref invocationCount) == 1)
                    {
                        firstCandidatePath = path;
                        return;
                    }

                    secondCandidatePath = path;
                    cts.Cancel();
                },
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                checker.CheckIntegrity(library, cts.Token)
            );

            Assert.Equal(2, invocationCount);
            Assert.True(gateHeldDuringHook);
            Assert.NotNull(firstCandidatePath);
            Assert.NotNull(secondCandidatePath);
            Assert.True(File.Exists(secondCandidatePath));
            Assert.False(File.Exists(firstCandidatePath));
            Assert.Equal(brokenBytes, await File.ReadAllBytesAsync(secondCandidatePath!, ct));
            Assert.Equal(canonicalCh1Bytes, await File.ReadAllBytesAsync(canonicalCh1, ct));
            Assert.Equal(canonicalCh2Bytes, await File.ReadAllBytesAsync(canonicalCh2, ct));
            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            AssertNoRootProbeMarkers(notRoot, upscaledRoot);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Level is LogLevel.Warning or LogLevel.Error
                && entry.Message.Contains(secondCandidatePath!, StringComparison.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_UnavailableRootStillSurfacesAvailableRootArtifacts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "missing-orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(upscaledRoot);
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(ct);

            string artifactDirectory = Path.Combine(upscaledRoot, "Series");
            Directory.CreateDirectory(artifactDirectory);
            string staged = Path.Combine(
                artifactDirectory,
                $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}.cbz"
            );
            await File.WriteAllTextAsync(staged, "staged bytes", ct);
            File.SetLastWriteTimeUtc(staged, DateTime.UtcNow - TimeSpan.FromDays(2));

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            var checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(lib, ct);

            Assert.False(changed);
            Assert.True(File.Exists(staged));
            Assert.Equal("staged bytes", await File.ReadAllTextAsync(staged, ct));
            Assert.Equal(
                new[] { staged },
                Directory.GetFiles(upscaledRoot, "*", SearchOption.AllDirectories)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(staged, StringComparison.Ordinal)
                && entry.Message.Contains("staged publish archive", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("unavailable", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_UnavailableRootStillSurfacesAvailableRootLegacyPartialWarning()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        ConcurrentBag<string> probes = [];
        ConcurrentBag<string>? previousHook = InternalTestSeams.MutationProbeLog;
        InternalTestSeams.MutationProbeLog = probes;
        try
        {
            string notRoot = Path.Combine(temp, "missing-orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string artifactDirectory = Path.Combine(upscaledRoot, "Series");
            Directory.CreateDirectory(artifactDirectory);
            string legacyPath = Path.Combine(
                artifactDirectory,
                "Chapter 1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
            );
            byte[] legacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
            await File.WriteAllBytesAsync(legacyPath, legacyBytes, ct);

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.True(File.Exists(legacyPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, ct));
            Assert.Equal(
                new[] { legacyPath },
                Directory.GetFiles(upscaledRoot, "*", SearchOption.AllDirectories)
            );
            Assert.Empty(probes);
            AssertNoRootProbeMarkers(notRoot, upscaledRoot);
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(legacyPath, StringComparison.Ordinal)
                && entry.Message.Contains("legacy", StringComparison.Ordinal)
                && entry.Message.Contains("left untouched", StringComparison.Ordinal)
                && entry.Message.Contains(
                    "could not verify its configured roots",
                    StringComparison.Ordinal
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("unavailable", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            InternalTestSeams.MutationProbeLog = previousHook;
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("dangling")]
    [InlineData("loop")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_UnresolvableSymlinkOriginal_PreservesRowUpscaledAndLinkEntry(
        string linkKind
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string relative = Path.Combine("Series", "Ch1.cbz");
        string originalPath = Path.Combine(notRoot, relative);
        string upscaledPath = Path.Combine(upscaledRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        byte[] upscaledBytes = Encoding.UTF8.GetBytes("upscaled bytes");
        await File.WriteAllBytesAsync(upscaledPath, upscaledBytes, ct);

        string secondLinkPath = Path.Combine(
            Path.GetDirectoryName(originalPath)!,
            "LoopSecond.cbz"
        );
        if (linkKind == "dangling")
        {
            Assert.SkipWhen(
                !TryCreateLink(() =>
                    File.CreateSymbolicLink(
                        originalPath,
                        Path.Combine(temp, "unmounted-volume", "Ch1.cbz")
                    )
                ),
                "Symbolic links are not supported in this environment."
            );
        }
        else
        {
            Assert.SkipWhen(
                !TryCreateLink(() =>
                {
                    File.CreateSymbolicLink(originalPath, secondLinkPath);
                    File.CreateSymbolicLink(secondLinkPath, originalPath);
                }),
                "Symbolic links are not supported in this environment."
            );
            Assert.True(ArchiveFileSafety.IsExistingDirectoryEntryOrLink(secondLinkPath));
        }

        Assert.NotNull(new FileInfo(originalPath).LinkTarget);
        Assert.True(ArchiveFileSafety.IsExistingDirectoryEntryOrLink(originalPath));
        Assert.True(ArchiveFileSafety.IsUnresolvableLinkEntry(originalPath));

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = relative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(ArchiveFileSafety.IsExistingDirectoryEntryOrLink(originalPath));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.IsUpscaled);
        Assert.Equal(relative, reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("unverified", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains("is missing. Removing", StringComparison.Ordinal)
        );
        await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_BrokenCanonicalDirectorySymlink_RowOriginalMissing_ReturnsUnverifiedNotMissing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string canonicalDirectory = Path.Combine(notRoot, "Series");
        Assert.SkipWhen(
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(
                    canonicalDirectory,
                    Path.Combine(temp, "unmounted-volume")
                )
            ),
            "Symbolic links are not supported in this environment."
        );
        Assert.False(File.Exists(Path.Combine(canonicalDirectory, "Ch1.cbz")));
        Assert.True(
            ArchiveFileSafety.IsUnresolvableLinkEntry(Path.Combine(canonicalDirectory, "Ch1.cbz"))
        );

        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string relative = Path.Combine("Missing", "Ch1.cbz");
        string upscaledPath = Path.Combine(upscaledRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        byte[] upscaledBytes = Encoding.UTF8.GetBytes("upscaled bytes");
        await File.WriteAllBytesAsync(upscaledPath, upscaledBytes, ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = relative,
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.True(ArchiveFileSafety.IsExistingDirectoryEntryOrLink(canonicalDirectory));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        var reloaded = await ctx
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.IsUpscaled);
        Assert.Equal(relative, reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("unverified", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains("is missing. Removing", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_CorruptUpscaledComicInfo_ReportsInvalidAndPreservesArchive(
        bool chapterMarkedUpscaled
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string relative = Path.Combine("Series", "Ch1.cbz");
        string originalPath = Path.Combine(notRoot, relative);
        string upscaledPath = Path.Combine(upscaledRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        CreateCbz(
            originalPath,
            ("001.png", Encoding.UTF8.GetBytes("original page")),
            ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
        );
        CreateCbz(
            upscaledPath,
            ("001.png", Encoding.UTF8.GetBytes("upscaled page")),
            ("ComicInfo.xml", Encoding.UTF8.GetBytes("<ComicInfo><Series>broken"))
        );
        byte[] originalBefore = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] upscaledBefore = await File.ReadAllBytesAsync(upscaledPath, ct);

        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = relative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var realMetadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: realMetadata
        );
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        Assert.Equal(originalBefore, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.Equal(upscaledBefore, await File.ReadAllBytesAsync(upscaledPath, ct));
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(chapterMarkedUpscaled, reloaded.IsUpscaled);
        Assert.Equal(relative, reloaded.RelativePath);
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("ComicInfo.xml", StringComparison.Ordinal)
            && entry.Message.Contains("corrupt or unreadable", StringComparison.Ordinal)
            && entry.Message.Contains("invalid", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == lib.Id));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_MissingUpscaledComicInfo_IsCorrectedAndMarkedUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string relative = Path.Combine("Series", "Ch1.cbz");
        string originalPath = Path.Combine(notRoot, relative);
        string upscaledPath = Path.Combine(upscaledRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        CreateCbz(
            originalPath,
            ("001.png", Encoding.UTF8.GetBytes("original page")),
            ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
        );
        CreateCbz(upscaledPath, ("001.png", Encoding.UTF8.GetBytes("upscaled page")));
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = relative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(ct);

        var realMetadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: realMetadata
        );
        bool changed = await checker.CheckIntegrity(chapter, ct);

        Assert.True(changed);
        var reloaded = await ctx.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.True(reloaded.IsUpscaled);
        ExtractedMetadata written = await realMetadata.GetSeriesAndTitleFromComicInfoAsync(
            upscaledPath
        );
        Assert.Equal("Series", written.Series);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Information
            && entry.Message.Contains("Marking chapter as upscaled", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_OrphanInduction_MetadataEnsureFails_NoChapterCreatedAndFilesPreserved(
        bool corruptOriginal
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string relative = Path.Combine("Series", "Ch1.cbz");
        string originalPath = Path.Combine(notRoot, relative);
        string upscaledPath = Path.Combine(upscaledRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        byte[] validComicInfo = Encoding.UTF8.GetBytes(ValidComicInfoXml);
        byte[] corruptComicInfo = Encoding.UTF8.GetBytes("<ComicInfo><Series>broken");
        if (corruptOriginal)
        {
            CreateCbz(
                originalPath,
                ("001.png", Encoding.UTF8.GetBytes("original page")),
                ("ComicInfo.xml", corruptComicInfo)
            );
            CreateCbz(
                upscaledPath,
                ("001.png", Encoding.UTF8.GetBytes("upscaled page")),
                ("ComicInfo.xml", validComicInfo)
            );
        }
        else
        {
            CreateCbz(
                originalPath,
                ("001.png", Encoding.UTF8.GetBytes("original page")),
                ("ComicInfo.xml", validComicInfo)
            );
            CreateCbz(
                upscaledPath,
                ("001.png", Encoding.UTF8.GetBytes("upscaled page")),
                ("ComicInfo.xml", corruptComicInfo)
            );
        }

        byte[] originalBefore = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] upscaledBefore = await File.ReadAllBytesAsync(upscaledPath, ct);
        var foundOriginal = new FoundChapter(
            "Ch1.cbz",
            relative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        var foundUpscaled = new FoundChapter(
            "Ch1.cbz",
            relative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        _chapterRecognition
            .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundOriginal }.ToAsyncEnumerable());
        _chapterRecognition
            .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
            .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));
        var realMetadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        var logger = new CapturingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(
            ctx,
            new GenericFileSystem(),
            logger,
            metadata: realMetadata
        );

        ctx.Libraries.Add(lib);
        ctx.MangaSeries.Add(manga);
        await ctx.SaveChangesAsync(ct);

        bool changed = await checker.CheckIntegrity(lib, ct);

        Assert.False(changed);
        Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
        Assert.Equal(originalBefore, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.Equal(upscaledBefore, await File.ReadAllBytesAsync(upscaledPath, ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "Could not ensure metadata for orphaned",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("skipping chapter creation", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains("Created chapter entity", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    private const string CandidateOriginalBytes = "chapter B original bytes";
    private const string ChapterAUpscaledBytes = "chapter A upscaled bytes";

    private sealed record CandidateOwnershipScenario(
        Library Library,
        Manga Manga,
        Chapter ChapterA,
        Chapter ChapterB,
        string NotRoot,
        string UpscaledRoot,
        string CandidatePath,
        string UpscaledPath
    );

    private async Task<CandidateOwnershipScenario> SeedCandidateOwnershipScenarioAsync(
        IDbContextFactory<ApplicationDbContext> factory,
        string notRoot,
        string upscaledRoot,
        CancellationToken cancellationToken
    )
    {
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        await using ApplicationDbContext seed = await factory.CreateDbContextAsync(
            cancellationToken
        );
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "New Title", Library = library };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Legacy", Manga = manga });
        string chapterARelative = Path.Combine("Legacy", "Ch1.cbz");
        string chapterBRelative = Path.Combine("New Title", "Ch1.cbz");
        var chapterA = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = chapterARelative,
            Manga = manga,
            IsUpscaled = true,
        };
        var chapterB = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = chapterBRelative,
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapterA);
        manga.Chapters.Add(chapterB);
        library.MangaSeries.Add(manga);
        await seed.Database.EnsureCreatedAsync(cancellationToken);
        seed.Libraries.Add(library);
        await seed.SaveChangesAsync(cancellationToken);

        string candidatePath = Path.Combine(notRoot, chapterBRelative);
        string upscaledPath = Path.Combine(upscaledRoot, chapterARelative);
        Directory.CreateDirectory(Path.GetDirectoryName(candidatePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(candidatePath, CandidateOriginalBytes, cancellationToken);
        await File.WriteAllTextAsync(upscaledPath, ChapterAUpscaledBytes, cancellationToken);

        return new CandidateOwnershipScenario(
            library,
            manga,
            chapterA,
            chapterB,
            notRoot,
            upscaledRoot,
            candidatePath,
            upscaledPath
        );
    }

    private static LibraryScanCache CreateScanCache() => new();

    private void StubNoFoundChapters(string notRoot, string upscaledRoot)
    {
        _chapterRecognition
            .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
        _chapterRecognition
            .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<FoundChapter>());
    }

    private static LibraryScanCache CreateScanCacheWithOriginalIndex(
        int libraryId,
        CachedOriginalArchiveIndex cached
    )
    {
        var scanCache = new LibraryScanCache();
        scanCache.OriginalIndexes[libraryId] = cached;
        return scanCache;
    }

    private static Task<LibraryIntegrityChecker.CandidateOwnershipContext> InvokeLoadCandidateOwnershipContextAsync(
        LibraryIntegrityChecker checker,
        ApplicationDbContext context,
        Library library,
        Manga? manga,
        IReadOnlyCollection<string> mangaTitles,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache
    ) =>
        checker.LoadCandidateOwnershipContextAsync(
            context,
            library,
            manga,
            mangaTitles,
            cancellationToken,
            scanCache
        );

    private static Task<LibraryIntegrityChecker.CandidateOwnershipResult> InvokeEvaluateCandidateOwnershipAsync(
        LibraryIntegrityChecker checker,
        LibraryIntegrityChecker.CandidateOwnershipContext ownership,
        string candidatePath,
        string candidateRelative,
        int? excludedChapterId
    ) =>
        checker.EvaluateCandidateOwnershipAsync(
            ownership,
            candidatePath,
            candidateRelative,
            excludedChapterId
        );

    private static Task<bool> ProcessChapterByIdWithScanCacheAsync(
        LibraryIntegrityChecker checker,
        int chapterId,
        LibraryScanCache scanCache,
        CancellationToken cancellationToken
    ) => checker.ProcessChapterByIdAsync(chapterId, cancellationToken, scanCache);

    private static void AssertCandidateOutcomePreserved(
        CandidateOwnershipScenario scenario,
        CapturingLogger<LibraryIntegrityChecker> logger,
        Chapter reloadedA,
        Chapter reloadedB
    )
    {
        Assert.Equal(Path.Combine("Legacy", "Ch1.cbz"), reloadedA.RelativePath);
        Assert.True(reloadedA.IsUpscaled);
        Assert.Equal(Path.Combine("New Title", "Ch1.cbz"), reloadedB.RelativePath);
        Assert.False(reloadedB.IsUpscaled);
        Assert.True(File.Exists(scenario.CandidatePath));
        Assert.Equal(CandidateOriginalBytes, File.ReadAllText(scenario.CandidatePath));
        Assert.True(File.Exists(scenario.UpscaledPath));
        Assert.Equal(ChapterAUpscaledBytes, File.ReadAllText(scenario.UpscaledPath));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("candidate ownership", StringComparison.OrdinalIgnoreCase)
            && entry.Message.Contains("stale or incomplete", StringComparison.OrdinalIgnoreCase)
            && entry.Message.Contains("preserving", StringComparison.OrdinalIgnoreCase)
        );
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateOwnership_StaleIndexFromContinuousInvalidation_FailsClosedAndPreservesAll()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string temp = Directory.CreateTempSubdirectory().FullName;
        string dbFile = Path.Combine(temp, "stale-index.db");
        var cached = new CachedOriginalArchiveIndex();
        int invalidate = 0;
        var interceptor = new InvalidatingCommandInterceptor(command =>
        {
            if (Volatile.Read(ref invalidate) == 0)
            {
                return;
            }

            cached.Invalidate();
            // Fail the original-index chapter load while it is continuously invalidated, so the
            // bounded reload loop returns a stale index whose entry list predates this library
            // state (the other chapter's original is absent from it). Worker chapter loads include
            // the Libraries table; only the index projection queries Chapters directly.
            if (
                command.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                && !command.Contains("\"Libraries\"", StringComparison.OrdinalIgnoreCase)
            )
            {
                throw new InvalidOperationException(
                    "simulated concurrent database failure during original archive index load"
                );
            }
        });
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite($"Data Source={dbFile}")
            .AddInterceptors(interceptor)
            .Options;
        var factory = new OptionsDbContextFactory(options);
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            CandidateOwnershipScenario scenario = await SeedCandidateOwnershipScenarioAsync(
                factory,
                notRoot,
                upscaledRoot,
                ct
            );
            LibraryScanCache scanCache = CreateScanCacheWithOriginalIndex(
                scenario.Library.Id,
                cached
            );

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Ch1", "1")));
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                factory: factory
            );

            Volatile.Write(ref invalidate, 1);

            LibraryIntegrityChecker.CandidateOwnershipContext ownership =
                await InvokeLoadCandidateOwnershipContextAsync(
                    checker,
                    ctx,
                    scenario.Library,
                    scenario.Manga,
                    [scenario.Manga.PrimaryTitle, "Legacy"],
                    ct,
                    scanCache
                );
            Assert.True(ownership.IsUnverifiable);
            string? reason = ownership.UnverifiableReason;
            Assert.NotNull(reason);
            Assert.Contains("stale", reason, StringComparison.OrdinalIgnoreCase);

            LibraryIntegrityChecker.CandidateOwnershipResult evaluation =
                await InvokeEvaluateCandidateOwnershipAsync(
                    checker,
                    ownership,
                    scenario.CandidatePath,
                    Path.GetRelativePath(scenario.NotRoot, scenario.CandidatePath),
                    scenario.ChapterA.Id
                );
            Assert.False(evaluation.IsOwned);
            Assert.Equal("IndexUnverifiable", evaluation.Rejection.ToString());

            logger.Entries.Clear();
            bool changed = await ProcessChapterByIdWithScanCacheAsync(
                checker,
                scenario.ChapterA.Id,
                scanCache,
                ct
            );
            Assert.True(changed);
            Volatile.Write(ref invalidate, 0);

            await using ApplicationDbContext verify = await factory.CreateDbContextAsync(ct);
            var reloadedA = await verify
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == scenario.ChapterA.Id, ct);
            var reloadedB = await verify
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == scenario.ChapterB.Id, ct);
            Assert.Equal(2, await verify.Chapters.CountAsync(ct));
            AssertCandidateOutcomePreserved(scenario, logger, reloadedA, reloadedB);
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateOwnership_StaleCompleteIndexFromContinuousInvalidation_FailsClosedAndPreservesAll()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string temp = Directory.CreateTempSubdirectory().FullName;
        string dbFile = Path.Combine(temp, "stale-complete-index.db");
        var cached = new CachedOriginalArchiveIndex();
        int invalidate = 0;
        int invalidatedLoads = 0;
        var interceptor = new InvalidatingCommandInterceptor(command =>
        {
            if (Volatile.Read(ref invalidate) == 0)
            {
                return;
            }

            // Invalidate the cached index during every original-index chapter projection load
            // while still letting each load finish with a complete index. After the bounded reload
            // loop the cache returns a complete index that is marked stale.
            if (
                command.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                && !command.Contains("\"Libraries\"", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref invalidatedLoads);
                cached.Invalidate();
            }
        });
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite($"Data Source={dbFile}")
            .AddInterceptors(interceptor)
            .Options;
        var factory = new OptionsDbContextFactory(options);
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            CandidateOwnershipScenario scenario = await SeedCandidateOwnershipScenarioAsync(
                factory,
                notRoot,
                upscaledRoot,
                ct
            );
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

            OriginalArchiveIndex complete = await cached.GetAsync(
                token => OriginalArchiveIndex.LoadForLibraryAsync(ctx, scenario.Library, token),
                ct
            );
            Assert.True(complete.IsComplete);
            Assert.False(complete.IsStale);
            Assert.NotEmpty(complete.Entries);
            cached.Invalidate();

            LibraryScanCache scanCache = CreateScanCacheWithOriginalIndex(
                scenario.Library.Id,
                cached
            );
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Ch1", "1")));
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                factory: factory
            );

            Volatile.Write(ref invalidate, 1);

            OriginalArchiveIndex staleComplete = await cached.GetAsync(
                token => OriginalArchiveIndex.LoadForLibraryAsync(ctx, scenario.Library, token),
                ct
            );
            Assert.True(staleComplete.IsComplete);
            Assert.True(staleComplete.IsStale);
            Assert.NotEmpty(staleComplete.Entries);
            Assert.True(Volatile.Read(ref invalidatedLoads) >= 3);

            LibraryIntegrityChecker.CandidateOwnershipContext ownership =
                await InvokeLoadCandidateOwnershipContextAsync(
                    checker,
                    ctx,
                    scenario.Library,
                    scenario.Manga,
                    [scenario.Manga.PrimaryTitle, "Legacy"],
                    ct,
                    scanCache
                );
            Assert.True(ownership.IsUnverifiable);
            string? reason = ownership.UnverifiableReason;
            Assert.NotNull(reason);
            Assert.Contains("stale", reason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("incomplete", reason, StringComparison.OrdinalIgnoreCase);

            LibraryIntegrityChecker.CandidateOwnershipResult evaluation =
                await InvokeEvaluateCandidateOwnershipAsync(
                    checker,
                    ownership,
                    scenario.CandidatePath,
                    Path.GetRelativePath(scenario.NotRoot, scenario.CandidatePath),
                    scenario.ChapterA.Id
                );
            Assert.False(evaluation.IsOwned);
            Assert.Equal("IndexUnverifiable", evaluation.Rejection.ToString());

            logger.Entries.Clear();
            bool changed = await ProcessChapterByIdWithScanCacheAsync(
                checker,
                scenario.ChapterA.Id,
                scanCache,
                ct
            );
            Assert.True(changed);
            Volatile.Write(ref invalidate, 0);

            await using ApplicationDbContext verify = await factory.CreateDbContextAsync(ct);
            var reloadedA = await verify
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == scenario.ChapterA.Id, ct);
            var reloadedB = await verify
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == scenario.ChapterB.Id, ct);
            Assert.Equal(2, await verify.Chapters.CountAsync(ct));
            AssertCandidateOutcomePreserved(scenario, logger, reloadedA, reloadedB);
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateOwnership_IncompleteIndex_FailsClosedAndPreservesAll()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            CandidateOwnershipScenario scenario = await SeedCandidateOwnershipScenarioAsync(
                _factory,
                notRoot,
                upscaledRoot,
                ct
            );
            var indexLoadFailure = new InvalidatingCommandInterceptor(command =>
            {
                if (
                    command.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                    && !command.Contains("\"Libraries\"", StringComparison.OrdinalIgnoreCase)
                )
                {
                    throw new InvalidOperationException("simulated database load failure");
                }
            });
            DbContextOptions<ApplicationDbContext> checkerOptions = _db.CreateOptions(builder =>
                builder.AddInterceptors(indexLoadFailure)
            );
            var checkerFactory = new OptionsDbContextFactory(checkerOptions);
            await using ApplicationDbContext checkerContext = new(checkerOptions);
            var cached = new CachedOriginalArchiveIndex();
            LibraryScanCache scanCache = CreateScanCacheWithOriginalIndex(
                scenario.Library.Id,
                cached
            );

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Ch1", "1")));
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                checkerContext,
                new GenericFileSystem(),
                logger,
                factory: checkerFactory
            );

            LibraryIntegrityChecker.CandidateOwnershipContext ownership =
                await InvokeLoadCandidateOwnershipContextAsync(
                    checker,
                    checkerContext,
                    scenario.Library,
                    scenario.Manga,
                    [scenario.Manga.PrimaryTitle, "Legacy"],
                    ct,
                    scanCache
                );
            Assert.True(ownership.IsUnverifiable);
            string? reason = ownership.UnverifiableReason;
            Assert.NotNull(reason);
            Assert.Contains("incomplete", reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("simulated database load failure", reason, StringComparison.Ordinal);

            LibraryIntegrityChecker.CandidateOwnershipResult evaluation =
                await InvokeEvaluateCandidateOwnershipAsync(
                    checker,
                    ownership,
                    scenario.CandidatePath,
                    Path.GetRelativePath(scenario.NotRoot, scenario.CandidatePath),
                    scenario.ChapterA.Id
                );
            Assert.False(evaluation.IsOwned);
            Assert.Equal("IndexUnverifiable", evaluation.Rejection.ToString());

            logger.Entries.Clear();
            bool changed = await ProcessChapterByIdWithScanCacheAsync(
                checker,
                scenario.ChapterA.Id,
                scanCache,
                ct
            );
            Assert.True(changed);

            var reloadedA = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == scenario.ChapterA.Id, ct);
            var reloadedB = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == scenario.ChapterB.Id, ct);
            Assert.Equal(2, await ctx.Chapters.CountAsync(ct));
            AssertCandidateOutcomePreserved(scenario, logger, reloadedA, reloadedB);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateOwnership_CompleteIndex_StillClassifiesCandidates()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            CandidateOwnershipScenario scenario = await SeedCandidateOwnershipScenarioAsync(
                _factory,
                notRoot,
                upscaledRoot,
                ct
            );
            OriginalArchiveIndex complete = await OriginalArchiveIndex.LoadForLibraryAsync(
                ctx,
                scenario.Library,
                ct
            );
            Assert.True(complete.IsComplete);
            var cached = new CachedOriginalArchiveIndex();
            OriginalArchiveIndex published = await cached.GetAsync(
                _ => Task.FromResult(complete),
                ct
            );
            Assert.Same(complete, published);
            LibraryScanCache scanCache = CreateScanCacheWithOriginalIndex(
                scenario.Library.Id,
                cached
            );

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Ch1", "1")));
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            LibraryIntegrityChecker.CandidateOwnershipContext ownership =
                await InvokeLoadCandidateOwnershipContextAsync(
                    checker,
                    ctx,
                    scenario.Library,
                    scenario.Manga,
                    [scenario.Manga.PrimaryTitle, "Legacy"],
                    ct,
                    scanCache
                );
            Assert.False(ownership.IsUnverifiable);

            LibraryIntegrityChecker.CandidateOwnershipResult otherChapterCandidate =
                await InvokeEvaluateCandidateOwnershipAsync(
                    checker,
                    ownership,
                    scenario.CandidatePath,
                    Path.GetRelativePath(scenario.NotRoot, scenario.CandidatePath),
                    scenario.ChapterA.Id
                );
            Assert.False(otherChapterCandidate.IsOwned);
            Assert.Equal("OtherChapterOriginal", otherChapterCandidate.Rejection.ToString());

            string ownCandidatePath = Path.Combine(notRoot, "New Title", "OwnNew.cbz");
            LibraryIntegrityChecker.CandidateOwnershipResult ownCandidate =
                await InvokeEvaluateCandidateOwnershipAsync(
                    checker,
                    ownership,
                    ownCandidatePath,
                    Path.Combine("New Title", "OwnNew.cbz"),
                    scenario.ChapterA.Id
                );
            Assert.True(ownCandidate.IsOwned);
            Assert.Equal("None", ownCandidate.Rejection.ToString());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateOwnership_IncompleteIndexNoCandidateOnDisk_FailsClosedAndPreservesRowAndFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            // An incomplete original archive index with no original candidate anywhere on disk:
            // the candidate loop never runs, so only the no-candidate fail-closed guard can stop
            // the chapter from being reported Missing and removed.
            var indexLoadFailure = new InvalidatingCommandInterceptor(command =>
            {
                if (
                    command.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                    && !command.Contains("\"Libraries\"", StringComparison.OrdinalIgnoreCase)
                )
                {
                    throw new InvalidOperationException("simulated database load failure");
                }
            });
            DbContextOptions<ApplicationDbContext> checkerOptions = _db.CreateOptions(builder =>
                builder.AddInterceptors(indexLoadFailure)
            );
            var checkerFactory = new OptionsDbContextFactory(checkerOptions);
            await using ApplicationDbContext checkerContext = new(checkerOptions);
            var cached = new CachedOriginalArchiveIndex();
            LibraryScanCache scanCache = CreateScanCacheWithOriginalIndex(library.Id, cached);

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", "1")));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                checkerContext,
                new GenericFileSystem(),
                logger,
                factory: checkerFactory
            );

            bool changed = await ProcessChapterByIdWithScanCacheAsync(
                checker,
                chapter.Id,
                scanCache,
                ct
            );

            Assert.True(changed);
            Assert.Empty(Directory.EnumerateFileSystemEntries(notRoot));
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("candidate ownership", StringComparison.OrdinalIgnoreCase)
                && entry.Message.Contains("stale or incomplete", StringComparison.OrdinalIgnoreCase)
                && entry.Message.Contains("preserving", StringComparison.OrdinalIgnoreCase)
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateOwnership_IncompleteIndex_AlternateUpscaleCandidateFailsClosedAndPreservesAll()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notRoot, relative);
            string alternateUpscaledPath = Path.Combine(upscaledRoot, "OldSeries", "Ch1.cbz");
            string canonicalUpscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(alternateUpscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "series original bytes", ct);
            await File.WriteAllTextAsync(alternateUpscaledPath, "alternate upscaled bytes", ct);

            var indexLoadFailure = new InvalidatingCommandInterceptor(command =>
            {
                if (
                    command.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                    && !command.Contains("\"Libraries\"", StringComparison.OrdinalIgnoreCase)
                )
                {
                    throw new InvalidOperationException("simulated database load failure");
                }
            });
            DbContextOptions<ApplicationDbContext> checkerOptions = _db.CreateOptions(builder =>
                builder.AddInterceptors(indexLoadFailure)
            );
            var checkerFactory = new OptionsDbContextFactory(checkerOptions);
            await using ApplicationDbContext checkerContext = new(checkerOptions);
            var cached = new CachedOriginalArchiveIndex();
            LibraryScanCache scanCache = CreateScanCacheWithOriginalIndex(library.Id, cached);

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", "1")));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                checkerContext,
                new GenericFileSystem(),
                logger,
                factory: checkerFactory
            );

            bool changed = await ProcessChapterByIdWithScanCacheAsync(
                checker,
                chapter.Id,
                scanCache,
                ct
            );

            Assert.False(changed);
            Assert.True(File.Exists(originalPath));
            Assert.Equal("series original bytes", await File.ReadAllTextAsync(originalPath, ct));
            Assert.True(File.Exists(alternateUpscaledPath));
            Assert.Equal(
                "alternate upscaled bytes",
                await File.ReadAllTextAsync(alternateUpscaledPath, ct)
            );
            Assert.False(File.Exists(canonicalUpscaledPath));
            var reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "alternate upscale candidate",
                    StringComparison.OrdinalIgnoreCase
                )
                && entry.Message.Contains("candidate ownership", StringComparison.OrdinalIgnoreCase)
                && entry.Message.Contains("incomplete", StringComparison.OrdinalIgnoreCase)
                && entry.Message.Contains("preserving", StringComparison.OrdinalIgnoreCase)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static Task<bool> InvokeCheckForOrphanedFilesAsync(
        LibraryIntegrityChecker checker,
        Library library,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    ) =>
        checker.CheckForOrphanedFiles(
            library,
            new SynchronousProgress<IntegrityProgress>(_ => { }),
            0,
            cancellationToken,
            scanCache: scanCache
        );

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckForOrphanedFiles_HealthyChapters_QueriesAreBoundedAndIndependentOfCount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new CountingCommandInterceptor();
        DbContextOptions<ApplicationDbContext> options = _db.CreateOptions(builder =>
            builder.AddInterceptors(interceptor)
        );
        var factory = new OptionsDbContextFactory(options);
        await using (ApplicationDbContext schema = factory.CreateDbContext())
        {
            await schema.Database.EnsureCreatedAsync(ct);
        }

        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

        async Task<(
            int TotalCommands,
            int ChapterQueries,
            int LibraryGraphQueries,
            long SnapshotFullReloads,
            long SnapshotRowsLoaded,
            long SnapshotTargetedRefreshes,
            int FullSnapshotSelects
        )> RunAsync(int chapterCount)
        {
            string temp = Directory.CreateTempSubdirectory().FullName;
            try
            {
                string notRoot = Path.Combine(temp, "orig");
                string upscaledRoot = Path.Combine(temp, "up");
                Directory.CreateDirectory(notRoot);
                Directory.CreateDirectory(upscaledRoot);
                string seriesTitle = $"Series{chapterCount}";
                var library = new Library
                {
                    Name = $"Lib{chapterCount}",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                };
                var manga = new Manga { PrimaryTitle = seriesTitle, Library = library };
                var foundOriginals = new List<FoundChapter>();
                var foundUpscaled = new List<FoundChapter>();
                for (int i = 1; i <= chapterCount; i++)
                {
                    string relative = Path.Combine(seriesTitle, $"Ch{i}.cbz");
                    string originalPath = Path.Combine(notRoot, relative);
                    string upscaledPath = Path.Combine(upscaledRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                    Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                    await File.WriteAllTextAsync(originalPath, $"orig {i}", ct);
                    await File.WriteAllTextAsync(upscaledPath, $"up {i}", ct);
                    manga.Chapters.Add(
                        new Chapter
                        {
                            FileName = $"Ch{i}.cbz",
                            RelativePath = relative,
                            Manga = manga,
                            IsUpscaled = true,
                        }
                    );
                    foundOriginals.Add(
                        new FoundChapter(
                            $"Ch{i}.cbz",
                            relative,
                            ChapterStorageType.Cbz,
                            new ExtractedMetadata(seriesTitle, "Ch1", "1")
                        )
                    );
                    foundUpscaled.Add(
                        new FoundChapter(
                            $"Ch{i}.cbz",
                            relative,
                            ChapterStorageType.Cbz,
                            new ExtractedMetadata(seriesTitle, "Ch1", "1")
                        )
                    );
                }

                await using (ApplicationDbContext seed = factory.CreateDbContext())
                {
                    library.MangaSeries.Add(manga);
                    seed.Libraries.Add(library);
                    await seed.SaveChangesAsync(ct);
                }

                _chapterRecognition
                    .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                    .Returns(foundOriginals.ToAsyncEnumerable());
                _chapterRecognition
                    .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                    .Returns(foundUpscaled.ToAsyncEnumerable());

                var logger = new CapturingLogger<LibraryIntegrityChecker>();
                await using ApplicationDbContext ctx = factory.CreateDbContext();
                LibraryIntegrityChecker checker = CreateChecker(
                    ctx,
                    new GenericFileSystem(),
                    logger,
                    factory: factory
                );
                LibraryScanCache scanCache = CreateScanCache();
                interceptor.Reset();
                bool changed = await InvokeCheckForOrphanedFilesAsync(
                    checker,
                    library,
                    scanCache,
                    ct
                );

                Assert.False(changed);
                Assert.Equal(
                    chapterCount,
                    await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
                );
                Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
                await _metadata
                    .DidNotReceive()
                    .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
                await _metadata
                    .DidNotReceive()
                    .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
                Assert.Equal(
                    chapterCount,
                    Directory.GetFiles(notRoot, "*", SearchOption.AllDirectories).Length
                );
                Assert.Equal(
                    chapterCount,
                    Directory.GetFiles(upscaledRoot, "*", SearchOption.AllDirectories).Length
                );
                for (int i = 1; i <= chapterCount; i++)
                {
                    string relative = Path.Combine(seriesTitle, $"Ch{i}.cbz");
                    Assert.Equal(
                        $"orig {i}",
                        await File.ReadAllTextAsync(Path.Combine(notRoot, relative), ct)
                    );
                    Assert.Equal(
                        $"up {i}",
                        await File.ReadAllTextAsync(Path.Combine(upscaledRoot, relative), ct)
                    );
                }

                IReadOnlyList<string> commands = interceptor.Commands;
                return (
                    commands.Count,
                    commands.Count(command =>
                        command.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                    ),
                    commands.Count(command =>
                        command.Contains("FROM \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
                    ),
                    checker.OrphanSnapshotFullReloadCount,
                    checker.OrphanSnapshotRowsLoadedCount,
                    checker.OrphanSnapshotTargetedRefreshCount,
                    commands.Count(IsFullChapterSnapshotSelectCommand)
                );
            }
            finally
            {
                Directory.Delete(temp, recursive: true);
            }
        }

        (
            int TotalCommands,
            int ChapterQueries,
            int LibraryGraphQueries,
            long SnapshotFullReloads,
            long SnapshotRowsLoaded,
            long SnapshotTargetedRefreshes,
            int FullSnapshotSelects
        ) small = await RunAsync(4);
        (
            int TotalCommands,
            int ChapterQueries,
            int LibraryGraphQueries,
            long SnapshotFullReloads,
            long SnapshotRowsLoaded,
            long SnapshotTargetedRefreshes,
            int FullSnapshotSelects
        ) large = await RunAsync(12);

        Assert.Equal(small.TotalCommands, large.TotalCommands);
        Assert.Equal(small.ChapterQueries, large.ChapterQueries);
        Assert.Equal(small.LibraryGraphQueries, large.LibraryGraphQueries);
        Assert.InRange(large.ChapterQueries, 1, 4);
        Assert.Equal(1L, small.SnapshotFullReloads);
        Assert.Equal(1L, large.SnapshotFullReloads);
        Assert.Equal(1, small.FullSnapshotSelects);
        Assert.Equal(1, large.FullSnapshotSelects);
        Assert.Equal(4L, small.SnapshotRowsLoaded);
        Assert.Equal(12L, large.SnapshotRowsLoaded);
        Assert.Equal(0L, small.SnapshotTargetedRefreshes);
        Assert.Equal(0L, large.SnapshotTargetedRefreshes);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckForOrphanedFiles_MultipleOrphanCreations_DeltaIndexRejectsSymlinkAlias()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string temp = Directory.CreateTempSubdirectory().FullName;
        var interceptor = new CountingCommandInterceptor();
        DbContextOptions<ApplicationDbContext> options = _db.CreateOptions(builder =>
            builder.AddInterceptors(interceptor)
        );
        var factory = new OptionsDbContextFactory(options);
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(Path.Combine(notRoot, "Old"));
            Directory.CreateDirectory(Path.Combine(notRoot, "Series"));
            string orphan1Source = Path.Combine(notRoot, "Old", "Orphan1.cbz");
            string orphan2Source = Path.Combine(notRoot, "Old", "Orphan2.cbz");
            string orphan1Target = Path.Combine(notRoot, "Series", "Orphan1.cbz");
            string aliasPath = Path.Combine(notRoot, "Series", "Alias.cbz");
            byte[] orphan1Bytes = Encoding.UTF8.GetBytes("orphan one bytes");
            CreateCbz(
                orphan1Source,
                ("001.png", orphan1Bytes),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            CreateCbz(
                orphan2Source,
                ("001.png", Encoding.UTF8.GetBytes("orphan two bytes")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            Assert.SkipWhen(
                !TryCreateLink(() => File.CreateSymbolicLink(aliasPath, orphan1Target)),
                "Symbolic links are not supported in this environment."
            );

            await using (ApplicationDbContext seed = factory.CreateDbContext())
            {
                await seed.Database.EnsureCreatedAsync(ct);
                var library = new Library
                {
                    Name = "Lib",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                };
                var manga = new Manga { PrimaryTitle = "Series", Library = library };
                library.MangaSeries.Add(manga);
                seed.Libraries.Add(library);
                await seed.SaveChangesAsync(ct);
            }

            Library librarySeed;
            await using (ApplicationDbContext seed = factory.CreateDbContext())
            {
                librarySeed = await seed.Libraries.AsNoTracking().FirstAsync(ct);
            }

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _upscalerJsonHandling
                .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));
            var found = new[]
            {
                new FoundChapter(
                    "Orphan1.cbz",
                    Path.Combine("Old", "Orphan1.cbz"),
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Series", "Ch1", "1")
                ),
                new FoundChapter(
                    "Orphan2.cbz",
                    Path.Combine("Old", "Orphan2.cbz"),
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Series", "Ch1", "1")
                ),
                new FoundChapter(
                    "Alias.cbz",
                    Path.Combine("Series", "Alias.cbz"),
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Series", "Ch1", "1")
                ),
            };
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(found.ToAsyncEnumerable());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(Array.Empty<FoundChapter>().ToAsyncEnumerable());

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            await using ApplicationDbContext ctx = factory.CreateDbContext();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                factory: factory
            );
            interceptor.Reset();
            bool changed = await InvokeCheckForOrphanedFilesAsync(
                checker,
                librarySeed,
                CreateScanCache(),
                ct
            );

            Assert.True(changed);
            Assert.Equal(2, await ctx.Chapters.CountAsync(ct));
            var chapters = await ctx.Chapters.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
            Assert.Equal(
                new[]
                {
                    Path.Combine("Series", "Orphan1.cbz"),
                    Path.Combine("Series", "Orphan2.cbz"),
                },
                chapters.Select(c => c.RelativePath).ToArray()
            );
            Assert.True(File.Exists(orphan1Target));
            Assert.True(File.Exists(Path.Combine(notRoot, "Series", "Orphan2.cbz")));
            Assert.False(File.Exists(orphan1Source));
            Assert.False(File.Exists(orphan2Source));
            Assert.True(File.Exists(aliasPath));
            Assert.Equal(
                await File.ReadAllBytesAsync(orphan1Target, ct),
                await File.ReadAllBytesAsync(aliasPath, ct)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "existing chapter's original path",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);

            int fullIndexTitleLoads = interceptor.Commands.Count(command =>
                command.Contains(
                    "FROM \"MangaAlternativeTitles\"",
                    StringComparison.OrdinalIgnoreCase
                ) && !command.Contains("FROM \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
            );
            // One cached index load, one fresh epoch index load after invalidation, and one
            // cached-index republication reload after the epoch creates the first chapter;
            // subsequent orphan creations publish deltas without reloading the full index.
            Assert.InRange(fullIndexTitleLoads, 1, 3);
            Assert.Equal(1L, checker.OrphanSnapshotFullReloadCount);
            Assert.Equal(0L, checker.OrphanSnapshotRowsLoadedCount);
            int libraryGraphLoads = interceptor.Commands.Count(command =>
                command.Contains("FROM \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
                && command.Contains("MangaAlternativeTitles", StringComparison.OrdinalIgnoreCase)
                && command.Contains("\"LibraryId\" = @", StringComparison.Ordinal)
            );
            // One cached library graph load plus one fresh mutation-epoch original index load
            // (which reads MangaSeries/OtherTitles for the library).
            Assert.Equal(2, libraryGraphLoads);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MultipleMetadataCorrections_ProbeRootMutationOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        ConcurrentBag<string> probes = [];
        ConcurrentBag<string>? previousHook = InternalTestSeams.MutationProbeLog;
        InternalTestSeams.MutationProbeLog = probes;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            for (int i = 1; i <= 3; i++)
            {
                string relative = Path.Combine("Series", $"Ch{i}.cbz");
                string fullPath = Path.Combine(notRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                CreateCbz(
                    fullPath,
                    ("001.png", Encoding.UTF8.GetBytes($"page {i}")),
                    ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
                );
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Ch{i}.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = false,
                    }
                );
            }

            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Old Title", "Ch1", "1"));
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            await _metadata
                .Received(3)
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
            Assert.Single(probes);
            Assert.DoesNotContain(
                Directory.EnumerateFiles(notRoot, "*", SearchOption.AllDirectories),
                file =>
                    Path.GetFileName(file)
                        .StartsWith(TempSiblingPath.RootAliasProbePrefix, StringComparison.Ordinal)
            );
            Assert.DoesNotContain(
                Directory.EnumerateFiles(upscaledRoot, "*", SearchOption.AllDirectories),
                file =>
                    Path.GetFileName(file)
                        .StartsWith(TempSiblingPath.RootAliasProbePrefix, StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            InternalTestSeams.MutationProbeLog = previousHook;
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_SurfacesPreservedSafetyArtifactOncePerScan()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "orig", ct);
            await File.WriteAllTextAsync(upscaledPath, "up", ct);
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = "Ch1.cbz",
                    RelativePath = relative,
                    Manga = manga,
                    IsUpscaled = true,
                }
            );
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string staged = Path.Combine(
                Path.GetDirectoryName(upscaledPath)!,
                $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}.cbz"
            );
            await File.WriteAllTextAsync(staged, "staged bytes", ct);

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
            _metadata
                .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
                .Do(_ => { });
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(staged, StringComparison.Ordinal)
                )
            );
            Assert.True(File.Exists(staged));
            Assert.Equal("staged bytes", await File.ReadAllTextAsync(staged, ct));
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_ManyMissingChapters_FilenameIndexBuildsBounded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            for (int i = 1; i <= 5; i++)
            {
                string relative = Path.Combine("Series", $"Ch{i}.cbz");
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Ch{i}.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = false,
                    }
                );
            }

            string strandedRelative = Path.Combine("Old Title", "Ch6.cbz");
            string strandedDirectory = Path.Combine(notRoot, "Old Title");
            Directory.CreateDirectory(strandedDirectory);
            string strandedPath = Path.Combine(notRoot, strandedRelative);
            CreateCbz(
                strandedPath,
                ("001.png", Encoding.UTF8.GetBytes("stranded page")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = "Ch6.cbz",
                    RelativePath = Path.Combine("Series", "Ch6.cbz"),
                    Manga = manga,
                    IsUpscaled = false,
                }
            );
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            var remaining = await ctx.Chapters.AsNoTracking().ToListAsync(ct);
            Chapter remainingChapter = Assert.Single(remaining);
            Assert.Equal(Path.Combine("Series", "Ch6.cbz"), remainingChapter.RelativePath);
            Assert.True(
                File.Exists(Path.Combine(notRoot, "Series", "Ch6.cbz")),
                string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}"))
            );
            Assert.False(File.Exists(strandedPath));
            Assert.Equal(2, checker.GetFilenameMapBuildCount(notRoot));
            Assert.Equal(0, checker.GetFilenameMapBuildCount(upscaledRoot));
            Assert.Equal(
                5,
                logger.Entries.Count(entry =>
                    entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MutationEpochCreation_DoesNotForceScanRootFilenameMapRebuildUnderConcurrency()
    {
        // Regression guard: creating a mutation epoch used to dirty every scan-cache root
        // filename map. When a parallel chapter worker migrated a stranded file first, another
        // worker searching the same root afterwards rebuilt the map a second time, so the
        // bounded per-root build count depended on chapter scheduling.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            string strandedPath = Path.Combine(notRoot, "Old Title", "Ch1.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(strandedPath)!);
            await File.WriteAllTextAsync(strandedPath, "original bytes", ct);

            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Series", "Ch1.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            var counters = new IntegrityCounters();
            await using var scanCache = new LibraryScanCache(counters);

            RootFilenameCandidateSnapshot initial = scanCache.SearchRootByFileName(
                notRoot,
                "Ch1.cbz"
            );
            Assert.True(initial.Complete);
            Assert.Equal([strandedPath], initial.Paths);
            Assert.Equal(1, counters.GetFilenameMapBuildCount(notRoot));

            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            try
            {
                (OriginalArchiveIndex? index, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                    await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
                Assert.NotNull(index);
                Assert.NotNull(epoch);
            }
            finally
            {
                await batch.DisposeAsync();
            }

            Task<RootFilenameCandidateSnapshot>[] searches = Enumerable
                .Range(0, 8)
                .Select(_ => Task.Run(() => scanCache.SearchRootByFileName(notRoot, "Ch1.cbz"), ct))
                .ToArray();
            RootFilenameCandidateSnapshot[] snapshots = await Task.WhenAll(searches);

            Assert.All(snapshots, snapshot =>
            {
                Assert.True(snapshot.Complete);
                Assert.Equal([strandedPath], snapshot.Paths);
            });
            Assert.Equal(1, counters.GetFilenameMapBuildCount(notRoot));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static Task<bool> InvokeEnsureRootAllowsMutationAsync(
        LibraryIntegrityChecker checker,
        Library library,
        string operation,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    ) => checker.EnsureRootAllowsMutationAsync(library, operation, scanCache, cancellationToken);

    private static void AssertNoRootProbeMarkers(params string?[] roots)
    {
        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            Assert.DoesNotContain(
                Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories),
                file =>
                    Path.GetFileName(file)
                        .StartsWith(TempSiblingPath.RootAliasProbePrefix, StringComparison.Ordinal)
            );
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("alias")]
    [Trait("Category", "Integration")]
    public async Task EnsureRootAllowsMutationAsync_CachedProceed_RevalidatesAndReprobesAfterRestore(
        string mutationKind
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        ConcurrentBag<string> probes = [];
        ConcurrentBag<string>? previousHook = InternalTestSeams.MutationProbeLog;
        InternalTestSeams.MutationProbeLog = probes;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Id = 7001,
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            LibraryScanCache scanCache = CreateScanCache();

            Assert.True(
                await InvokeEnsureRootAllowsMutationAsync(
                    checker,
                    library,
                    "first mutation",
                    scanCache,
                    ct
                )
            );
            Assert.Single(probes);
            AssertNoRootProbeMarkers(notRoot, upscaledRoot);

            if (mutationKind == "missing")
            {
                Directory.Delete(upscaledRoot);
            }
            else
            {
                Directory.Delete(upscaledRoot);
                Assert.SkipWhen(
                    !TryCreateLink(() => Directory.CreateSymbolicLink(upscaledRoot, notRoot)),
                    "Symbolic links are not supported in this environment."
                );
            }

            Assert.False(
                await InvokeEnsureRootAllowsMutationAsync(
                    checker,
                    library,
                    "invalidated mutation",
                    scanCache,
                    ct
                )
            );
            Assert.Single(probes);
            AssertNoRootProbeMarkers(notRoot, upscaledRoot);

            if (mutationKind == "missing")
            {
                Directory.CreateDirectory(upscaledRoot);
            }
            else
            {
                Directory.Delete(upscaledRoot);
                Directory.CreateDirectory(upscaledRoot);
            }

            Assert.True(
                await InvokeEnsureRootAllowsMutationAsync(
                    checker,
                    library,
                    "mutation after restore",
                    scanCache,
                    ct
                )
            );
            Assert.Equal(2, probes.Count);
            AssertNoRootProbeMarkers(notRoot, upscaledRoot);
        }
        finally
        {
            InternalTestSeams.MutationProbeLog = previousHook;
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("equal")]
    [InlineData("alias")]
    [InlineData("missing")]
    [Trait("Category", "Integration")]
    public async Task EnsureRootAllowsMutationAsync_CachedRefusalOrUnavailable_FailsClosedWithoutProbes(
        string scenario
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        ConcurrentBag<string> probes = [];
        ConcurrentBag<string>? previousHook = InternalTestSeams.MutationProbeLog;
        InternalTestSeams.MutationProbeLog = probes;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            string libraryNotRoot = notRoot;
            string libraryUpscaledRoot = upscaledRoot;
            if (scenario == "equal")
            {
                Directory.CreateDirectory(upscaledRoot);
                libraryNotRoot = notRoot;
                libraryUpscaledRoot = notRoot;
            }
            else if (scenario == "alias")
            {
                Assert.SkipWhen(
                    !TryCreateLink(() => Directory.CreateSymbolicLink(upscaledRoot, notRoot)),
                    "Symbolic links are not supported in this environment."
                );
            }

            var library = new Library
            {
                Id = 7002,
                Name = "Lib",
                NotUpscaledLibraryPath = libraryNotRoot,
                UpscaledLibraryPath = libraryUpscaledRoot,
            };
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            LibraryScanCache scanCache = CreateScanCache();

            Assert.False(
                await InvokeEnsureRootAllowsMutationAsync(
                    checker,
                    library,
                    "first refused mutation",
                    scanCache,
                    ct
                )
            );
            Assert.False(
                await InvokeEnsureRootAllowsMutationAsync(
                    checker,
                    library,
                    "second refused mutation",
                    scanCache,
                    ct
                )
            );

            Assert.Empty(probes);
            AssertNoRootProbeMarkers(notRoot, upscaledRoot);
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Message.Contains(
                        "Refusing library output operation",
                        StringComparison.Ordinal
                    )
                )
            );
            Assert.Equal(
                2,
                logger.Entries.Count(entry =>
                    entry.Message.Contains(
                        "Preserving all files and rows.",
                        StringComparison.Ordinal
                    )
                )
            );
        }
        finally
        {
            InternalTestSeams.MutationProbeLog = previousHook;
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_DirtyResurface_WarnsPreexistingArtifactOnceAndNewArtifactOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            CreateCbz(
                originalPath,
                ("001.png", Encoding.UTF8.GetBytes("orig page")),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = "Ch1.cbz",
                    RelativePath = relative,
                    Manga = manga,
                    IsUpscaled = false,
                }
            );
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string artifactDirectory = Path.GetDirectoryName(originalPath)!;
            string preexistingArtifact = Path.Combine(
                artifactDirectory,
                $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}.cbz"
            );
            string newArtifact = Path.Combine(
                artifactDirectory,
                $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}.cbz"
            );
            await File.WriteAllTextAsync(preexistingArtifact, "preexisting bytes", ct);
            StubStatefulMetadata(
                _ => new ExtractedMetadata("Old Title", "Ch1", "1"),
                _ =>
                {
                    if (!File.Exists(newArtifact))
                    {
                        File.WriteAllText(newArtifact, "new bytes");
                    }
                }
            );

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(preexistingArtifact, StringComparison.Ordinal)
                )
            );
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Level == LogLevel.Warning
                    && entry.Message.Contains(newArtifact, StringComparison.Ordinal)
                )
            );
            Assert.Equal("preexisting bytes", await File.ReadAllTextAsync(preexistingArtifact, ct));
            Assert.Equal("new bytes", await File.ReadAllTextAsync(newArtifact, ct));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckForOrphanedFiles_HealthyKnownGroups_SkipUpscalerJsonDetection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var profile = new UpscalerProfile
            {
                Name = "P",
                UpscalerMethod = UpscalerMethod.MangaJaNai,
                CompressionFormat = CompressionFormat.Avif,
                Quality = 50,
                ScalingFactor = ScaleFactor.TwoX,
            };
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var foundOriginals = new List<FoundChapter>();
            var foundUpscaled = new List<FoundChapter>();
            for (int i = 1; i <= 3; i++)
            {
                string relative = Path.Combine("Series", $"Both{i}.cbz");
                string originalPath = Path.Combine(notRoot, relative);
                string upscaledPath = Path.Combine(upscaledRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                await File.WriteAllTextAsync(originalPath, $"both orig {i}", ct);
                await File.WriteAllTextAsync(upscaledPath, $"both up {i}", ct);
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Both{i}.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = true,
                        UpscalerProfile = profile,
                    }
                );
                foundOriginals.Add(
                    new FoundChapter(
                        $"Both{i}.cbz",
                        relative,
                        ChapterStorageType.Cbz,
                        new ExtractedMetadata("Series", "Ch1", "1")
                    )
                );
                foundUpscaled.Add(
                    new FoundChapter(
                        $"Both{i}.cbz",
                        relative,
                        ChapterStorageType.Cbz,
                        new ExtractedMetadata("Series", "Ch1", "1")
                    )
                );
            }

            for (int i = 1; i <= 2; i++)
            {
                string relative = Path.Combine("Series", $"Orig{i}.cbz");
                string originalPath = Path.Combine(notRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                await File.WriteAllTextAsync(originalPath, $"orig only {i}", ct);
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Orig{i}.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = false,
                    }
                );
                foundOriginals.Add(
                    new FoundChapter(
                        $"Orig{i}.cbz",
                        relative,
                        ChapterStorageType.Cbz,
                        new ExtractedMetadata("Series", "Ch1", "1")
                    )
                );
            }

            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            ctx.UpscalerProfiles.Add(profile);
            await ctx.SaveChangesAsync(ct);

            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(foundOriginals.ToAsyncEnumerable());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(foundUpscaled.ToAsyncEnumerable());
            _upscalerJsonHandling
                .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await InvokeCheckForOrphanedFilesAsync(
                checker,
                library,
                CreateScanCache(),
                ct
            );

            Assert.False(changed);
            Assert.Equal(
                5,
                await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
            );
            await _upscalerJsonHandling
                .DidNotReceive()
                .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
            Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
            for (int i = 1; i <= 3; i++)
            {
                string relative = Path.Combine("Series", $"Both{i}.cbz");
                Assert.Equal(
                    $"both orig {i}",
                    await File.ReadAllTextAsync(Path.Combine(notRoot, relative), ct)
                );
                Assert.Equal(
                    $"both up {i}",
                    await File.ReadAllTextAsync(Path.Combine(upscaledRoot, relative), ct)
                );
            }
            for (int i = 1; i <= 2; i++)
            {
                string relative = Path.Combine("Series", $"Orig{i}.cbz");
                Assert.Equal(
                    $"orig only {i}",
                    await File.ReadAllTextAsync(Path.Combine(notRoot, relative), ct)
                );
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static Task<(
        LibraryIntegrityChecker.CandidateOwnershipContext Ownership,
        LibraryIntegrityChecker.CandidateOwnershipResult Result
    )> InvokeEvaluateCandidateOwnershipWithFreshIndexAsync(
        LibraryIntegrityChecker checker,
        ApplicationDbContext context,
        Library library,
        Manga manga,
        IReadOnlyCollection<string> mangaTitles,
        LibraryIntegrityChecker.CandidateOwnershipContext ownership,
        string candidatePath,
        string candidateRelative,
        int? excludedChapterId,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache
    ) =>
        checker.EvaluateCandidateOwnershipWithFreshIndexAsync(
            context,
            library,
            manga,
            mangaTitles,
            ownership,
            candidatePath,
            candidateRelative,
            excludedChapterId,
            cancellationToken,
            scanCache
        );

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateOwnership_IndexInvalidatedDuringMetadataRead_RetriesFreshIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            CandidateOwnershipScenario scenario = await SeedCandidateOwnershipScenarioAsync(
                _factory,
                notRoot,
                upscaledRoot,
                ct
            );
            OriginalArchiveIndex complete = await OriginalArchiveIndex.LoadForLibraryAsync(
                ctx,
                scenario.Library,
                ct
            );
            var cached = new CachedOriginalArchiveIndex();
            await cached.GetAsync(_ => Task.FromResult(complete), ct);
            LibraryScanCache scanCache = CreateScanCacheWithOriginalIndex(
                scenario.Library.Id,
                cached
            );
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            LibraryIntegrityChecker.CandidateOwnershipContext ownership =
                await InvokeLoadCandidateOwnershipContextAsync(
                    checker,
                    ctx,
                    scenario.Library,
                    scenario.Manga,
                    [scenario.Manga.PrimaryTitle, "Legacy"],
                    ct,
                    scanCache
                );

            int metadataReads = 0;
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(_ =>
                {
                    metadataReads++;
                    if (metadataReads == 1)
                    {
                        cached.Invalidate();
                    }

                    return Task.FromResult(new ExtractedMetadata("New Title", "Ch1", "1"));
                });

            string ownCandidatePath = Path.Combine(notRoot, "New Title", "OwnNew.cbz");
            (
                LibraryIntegrityChecker.CandidateOwnershipContext refreshedOwnership,
                LibraryIntegrityChecker.CandidateOwnershipResult result
            ) = await InvokeEvaluateCandidateOwnershipWithFreshIndexAsync(
                checker,
                ctx,
                scenario.Library,
                scenario.Manga,
                [scenario.Manga.PrimaryTitle, "Legacy"],
                ownership,
                ownCandidatePath,
                Path.GetRelativePath(notRoot, ownCandidatePath),
                scenario.ChapterA.Id,
                ct,
                scanCache
            );

            Assert.Equal(2, metadataReads);
            Assert.True(result.IsOwned);
            Assert.Equal("None", result.Rejection.ToString());
            OriginalArchiveIndex? refreshedIndex = (OriginalArchiveIndex?)refreshedOwnership.Index;
            Assert.NotNull(refreshedIndex);
            Assert.False(refreshedIndex!.IsStale);
            Assert.NotSame(complete, refreshedIndex);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateOwnership_IndexInvalidatedEveryMetadataRead_FailsClosedAfterBoundedRetries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            CandidateOwnershipScenario scenario = await SeedCandidateOwnershipScenarioAsync(
                _factory,
                notRoot,
                upscaledRoot,
                ct
            );
            OriginalArchiveIndex complete = await OriginalArchiveIndex.LoadForLibraryAsync(
                ctx,
                scenario.Library,
                ct
            );
            var cached = new CachedOriginalArchiveIndex();
            await cached.GetAsync(_ => Task.FromResult(complete), ct);
            LibraryScanCache scanCache = CreateScanCacheWithOriginalIndex(
                scenario.Library.Id,
                cached
            );
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            LibraryIntegrityChecker.CandidateOwnershipContext ownership =
                await InvokeLoadCandidateOwnershipContextAsync(
                    checker,
                    ctx,
                    scenario.Library,
                    scenario.Manga,
                    [scenario.Manga.PrimaryTitle, "Legacy"],
                    ct,
                    scanCache
                );

            int metadataReads = 0;
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(_ =>
                {
                    metadataReads++;
                    cached.Invalidate();
                    return Task.FromResult(new ExtractedMetadata("New Title", "Ch1", "1"));
                });

            string ownCandidatePath = Path.Combine(notRoot, "New Title", "OwnNew.cbz");
            (_, LibraryIntegrityChecker.CandidateOwnershipResult result) =
                await InvokeEvaluateCandidateOwnershipWithFreshIndexAsync(
                    checker,
                    ctx,
                    scenario.Library,
                    scenario.Manga,
                    [scenario.Manga.PrimaryTitle, "Legacy"],
                    ownership,
                    ownCandidatePath,
                    Path.GetRelativePath(notRoot, ownCandidatePath),
                    scenario.ChapterA.Id,
                    ct,
                    scanCache
                );

            Assert.Equal(4, metadataReads);
            Assert.False(result.IsOwned);
            Assert.Equal("IndexUnverifiable", result.Rejection.ToString());
            Assert.Equal(
                "the original archive index is stale because the library changed after it was loaded",
                result.UnverifiableReason
            );
            Assert.Equal(2, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(scenario.CandidatePath));
            Assert.True(File.Exists(scenario.UpscaledPath));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_MidScanOriginalReplacedByUpscaledSymlink_RefusesMutationAndPreservesFilesRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "original bytes", ct);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            string probe = Path.Combine(temp, "link-probe");
            Assert.SkipWhen(
                !TryCreateLink(() =>
                {
                    File.CreateSymbolicLink(probe, upscaledPath);
                    File.Delete(probe);
                }),
                "Symbolic links are not supported in this environment."
            );

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(false));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
            int analyzeCalls = 0;
            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(_ =>
                {
                    if (Interlocked.Increment(ref analyzeCalls) == 1)
                    {
                        File.Delete(originalPath);
                        File.CreateSymbolicLink(originalPath, upscaledPath);
                    }

                    return new PageDifferenceResult(["001.png"], []);
                });

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            await checker.CheckIntegrity(chapter, ct);

            Assert.Equal(1, analyzeCalls);
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.True(File.Exists(originalPath));
            FileSystemInfo? linkTarget = File.ResolveLinkTarget(
                originalPath,
                returnFinalTarget: false
            );
            Assert.NotNull(linkTarget);
            Assert.Equal(upscaledPath, linkTarget!.FullName);
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(originalPath, ct));
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing to verify upscaled chapter",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains("same physical file", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_MidScanOtherChapterOriginalSymlinkToUpscaled_RefusesDeletionAndPreservesTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string otherRelative = Path.Combine("Series", "Ch2.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            var otherChapter = new Chapter
            {
                FileName = "Ch2.cbz",
                RelativePath = otherRelative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            manga.Chapters.Add(otherChapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notRoot, relative);
            string otherOriginalPath = Path.Combine(notRoot, otherRelative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "chapter original bytes", ct);
            await File.WriteAllTextAsync(otherOriginalPath, "other original bytes", ct);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            string probe = Path.Combine(temp, "link-probe");
            Assert.SkipWhen(
                !TryCreateLink(() =>
                {
                    File.CreateSymbolicLink(probe, upscaledPath);
                    File.Delete(probe);
                }),
                "Symbolic links are not supported in this environment."
            );

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(false));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
            int analyzeCalls = 0;
            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(_ =>
                {
                    if (Interlocked.Increment(ref analyzeCalls) == 1)
                    {
                        File.Delete(otherOriginalPath);
                        File.CreateSymbolicLink(otherOriginalPath, upscaledPath);
                    }

                    return new PageDifferenceResult(["001.png"], []);
                });

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            await checker.CheckIntegrity(chapter, ct);

            Assert.Equal(2, analyzeCalls);
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.True(File.Exists(originalPath));
            Assert.Equal("chapter original bytes", await File.ReadAllTextAsync(originalPath, ct));
            Assert.True(File.Exists(otherOriginalPath));
            FileSystemInfo? linkTarget = File.ResolveLinkTarget(
                otherOriginalPath,
                returnFinalTarget: false
            );
            Assert.NotNull(linkTarget);
            Assert.Equal(upscaledPath, linkTarget!.FullName);
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(otherOriginalPath, ct));
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Chapter reloadedOther = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == otherChapter.Id, ct);
            Assert.Equal(otherRelative, reloadedOther.RelativePath);
            Assert.False(reloadedOther.IsUpscaled);
            Assert.Equal(2, await ctx.Chapters.CountAsync(ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "invalid upscaled archive removal",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains("same as", StringComparison.Ordinal)
                && entry.Message.Contains($"chapter {otherChapter.Id}", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing to delete invalid upscaled chapter",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_MidScanOriginalRenamedOntoUpscaledCandidate_RefusesDeletionAndPreservesFileRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "original bytes", ct);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(false));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Series", "Ch1", null)));
            int analyzeCalls = 0;
            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(_ =>
                {
                    if (Interlocked.Increment(ref analyzeCalls) == 1)
                    {
                        File.Move(originalPath, upscaledPath, overwrite: true);
                    }

                    return new PageDifferenceResult(["001.png"], []);
                });

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            await checker.CheckIntegrity(chapter, ct);

            Assert.Equal(2, analyzeCalls);
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("original bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.False(File.Exists(originalPath));
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Preserving archive during invalid upscaled archive removal",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(
                    "moved original archive expected at",
                    StringComparison.Ordinal
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing to delete invalid upscaled chapter",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_HealthyChapters_CreateNoMutationEpochOrFilenameMapBuilds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var profile = new UpscalerProfile
            {
                Name = "P",
                UpscalerMethod = UpscalerMethod.MangaJaNai,
                CompressionFormat = CompressionFormat.Avif,
                Quality = 50,
                ScalingFactor = ScaleFactor.TwoX,
            };
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
                UpscalerProfile = profile,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var foundOriginals = new List<FoundChapter>();
            var foundUpscaled = new List<FoundChapter>();
            for (int i = 1; i <= 3; i++)
            {
                string relative = Path.Combine("Series", $"Ch{i}.cbz");
                string originalPath = Path.Combine(notRoot, relative);
                string upscaledPath = Path.Combine(upscaledRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                await File.WriteAllTextAsync(originalPath, $"orig {i}", ct);
                await File.WriteAllTextAsync(upscaledPath, $"up {i}", ct);
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Ch{i}.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = true,
                    }
                );
                foundOriginals.Add(
                    new FoundChapter(
                        $"Ch{i}.cbz",
                        relative,
                        ChapterStorageType.Cbz,
                        new ExtractedMetadata("Series", "Ch1", "1")
                    )
                );
                foundUpscaled.Add(
                    new FoundChapter(
                        $"Ch{i}.cbz",
                        relative,
                        ChapterStorageType.Cbz,
                        new ExtractedMetadata("Series", "Ch1", "1")
                    )
                );
            }

            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            ctx.UpscalerProfiles.Add(profile);
            await ctx.SaveChangesAsync(ct);

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", null));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(foundOriginals.ToAsyncEnumerable());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(foundUpscaled.ToAsyncEnumerable());

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.Equal(
                3,
                await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
            );
            Assert.Equal(0, checker.MutationEpochCreateCount);
            Assert.Equal(0L, checker.MutationEpochOriginalIndexLoadCount);
            Assert.Equal(0L, checker.MutationEpochFilenameMapBuildCount);
            Assert.Empty(checker.FilenameMapBuildCountsByRoot);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
            for (int i = 1; i <= 3; i++)
            {
                string relative = Path.Combine("Series", $"Ch{i}.cbz");
                Assert.Equal(
                    $"orig {i}",
                    await File.ReadAllTextAsync(Path.Combine(notRoot, relative), ct)
                );
                Assert.Equal(
                    $"up {i}",
                    await File.ReadAllTextAsync(Path.Combine(upscaledRoot, relative), ct)
                );
            }

            await using ApplicationDbContext secondSeed = _db.CreateContext();
            string mutationNotRoot = Path.Combine(temp, "orig2");
            string mutationUpscaledRoot = Path.Combine(temp, "up2");
            Directory.CreateDirectory(mutationNotRoot);
            Directory.CreateDirectory(mutationUpscaledRoot);
            var mutationLibrary = new Library
            {
                Name = "MutationLib",
                NotUpscaledLibraryPath = mutationNotRoot,
                UpscaledLibraryPath = mutationUpscaledRoot,
            };
            var mutationManga = new Manga
            {
                PrimaryTitle = "Mutation Series",
                Library = mutationLibrary,
            };
            mutationManga.Chapters.Add(
                new Chapter
                {
                    FileName = "Ch1.cbz",
                    RelativePath = Path.Combine("Mutation Series", "Ch1.cbz"),
                    Manga = mutationManga,
                    IsUpscaled = false,
                }
            );
            mutationLibrary.MangaSeries.Add(mutationManga);
            secondSeed.Libraries.Add(mutationLibrary);
            await secondSeed.SaveChangesAsync(ct);
            _chapterRecognition
                .FindAllChaptersAt(mutationNotRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(mutationUpscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            await using ApplicationDbContext mutationContext = _db.CreateContext();
            var mutationLogger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker mutationChecker = CreateChecker(
                mutationContext,
                new GenericFileSystem(),
                mutationLogger
            );

            bool mutationChanged = await mutationChecker.CheckIntegrity(mutationLibrary, ct);

            Assert.True(mutationChanged);
            Assert.True(mutationChecker.MutationEpochCreateCount >= 1);
            Assert.Equal(
                0,
                await mutationContext.Chapters.CountAsync(
                    c => c.Manga.LibraryId == mutationLibrary.Id,
                    ct
                )
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_ManyMissingChapters_ShareSingleMutationEpochAndBoundedRootMaps()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(Path.Combine(notRoot, "Series"));
            Directory.CreateDirectory(upscaledRoot);
            await File.WriteAllTextAsync(Path.Combine(notRoot, "Series", "keep.txt"), "keep", ct);
            await File.WriteAllTextAsync(Path.Combine(upscaledRoot, "keep.txt"), "keep", ct);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            for (int i = 1; i <= 8; i++)
            {
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Ch{i}.cbz",
                        RelativePath = Path.Combine("Series", $"Ch{i}.cbz"),
                        Manga = manga,
                        IsUpscaled = false,
                    }
                );
            }

            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(
                0,
                await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
            );
            Assert.Equal(
                8,
                logger.Entries.Count(entry =>
                    entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
                )
            );
            Assert.Equal(1, checker.MutationEpochCreateCount);
            // Counts fresh epoch index loads: exactly one for the single reused batch here.
            // Cached-index republication reloads after a commit are separate, bounded and not
            // included in MutationEpochOriginalIndexLoadCount.
            Assert.Equal(1L, checker.MutationEpochOriginalIndexLoadCount);
            Assert.Equal(2L, checker.MutationEpochFilenameMapBuildCount);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            Assert.True(File.Exists(Path.Combine(notRoot, "Series", "keep.txt")));
            Assert.True(File.Exists(Path.Combine(upscaledRoot, "keep.txt")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_OriginalAppearsMidScanInOldTitleDirectory_PreservesRowAndUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            string oldTitleOriginalPath = Path.Combine(notRoot, "Old Title", "Ch1.cbz");
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMissingCommitValidation = () =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(oldTitleOriginalPath)!);
                    CreateCbz(
                        oldTitleOriginalPath,
                        ("001.png", Encoding.UTF8.GetBytes("page")),
                        ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
                    );
                },
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(oldTitleOriginalPath));
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("Preserving chapter", StringComparison.Ordinal)
                && entry.Message.Contains("during missing commit", StringComparison.Ordinal)
                && entry.Message.Contains(
                    "owned original archive remains or appeared",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains(
                    "Refusing to delete upscaled chapter",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_RootUnavailableBeforeFreshCommitEnumeration_PreservesRowAndUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMissingCommitValidation = () => Directory.Delete(notRoot, recursive: true),
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing to commit missing chapter removals",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_RowChangesDuringMissingCommit_PreservesRowAndUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);
            int chapterId = chapter.Id;

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMissingCommitValidation = () =>
                {
                    using ApplicationDbContext mutateContext = _db.CreateContext();
                    Chapter row = mutateContext.Chapters.First(c => c.Id == chapterId);
                    row.RelativePath = Path.Combine("Series", "Renamed.cbz");
                    mutateContext.SaveChanges();
                },
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapterId, ct);
            Assert.Equal(Path.Combine("Series", "Renamed.cbz"), reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "row changed after the missing observation",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ExceptionAfterMutationEpochCreation_ReleasesLibraryGateLease(
        bool scanByManga
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relativeA = Path.Combine("Series", "ChA.cbz");
            string relativeB = Path.Combine("Series", "ChB.cbz");
            var chapterA = new Chapter
            {
                FileName = "ChA.cbz",
                RelativePath = relativeA,
                Manga = manga,
                IsUpscaled = false,
            };
            var chapterB = new Chapter
            {
                FileName = "ChB.cbz",
                RelativePath = relativeB,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapterA);
            manga.Chapters.Add(chapterB);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string pathA = Path.Combine(notRoot, relativeA);
            Directory.CreateDirectory(Path.GetDirectoryName(pathA)!);
            await File.WriteAllTextAsync(pathA, "chapter a bytes", ct);

            StubStatefulMetadata(path =>
                path.EndsWith("ChA.cbz", StringComparison.Ordinal)
                    ? new ExtractedMetadata("Wrong Series", "Ch1", "1")
                    : new ExtractedMetadata("Series", "Ch1", "1")
            );
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMissingCommitValidation = () =>
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(cancellation.Token);
                },
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                if (scanByManga)
                {
                    await checker.CheckIntegrity(manga, cancellation.Token);
                }
                else
                {
                    await checker.CheckIntegrity(library, cancellation.Token);
                }
            });

            Assert.True(checker.MutationEpochCreateCount >= 1);

            LibraryArchiveMutationLease lease = await LibraryArchiveMutationGate
                .AcquireAsync([notRoot, upscaledRoot], ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            try
            {
                Assert.True(LibraryArchiveMutationGate.IsTracked(notRoot));
                Assert.True(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            }
            finally
            {
                lease.Dispose();
            }

            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));

            await using ApplicationDbContext secondContext = _db.CreateContext();
            var secondLogger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker secondChecker = CreateChecker(
                secondContext,
                new GenericFileSystem(),
                secondLogger
            );
            bool changed = scanByManga
                ? await secondChecker.CheckIntegrity(manga, ct)
                : await secondChecker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(
                1,
                await secondContext.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
            );
            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            Assert.DoesNotContain(secondLogger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_UnverifiedOldTitleCandidateAtMissingCommit_PreservesRowAndUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            string candidatePath = Path.Combine(notRoot, "Old Title", "Ch1.cbz");
            string differentSeriesXml =
                "<ComicInfo><Series>Different Series</Series><Title>Chapter 1</Title><Number>1</Number></ComicInfo>";
            StubStatefulMetadata(path =>
                string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(candidatePath),
                    StringComparison.Ordinal
                )
                    ? new ExtractedMetadata("Different Series", "Ch1", "1")
                    : new ExtractedMetadata("Series", "Ch1", "1")
            );
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMissingCommitValidation = () =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(candidatePath)!);
                    CreateCbz(
                        candidatePath,
                        ("001.png", Encoding.UTF8.GetBytes("page")),
                        ("ComicInfo.xml", Encoding.UTF8.GetBytes(differentSeriesXml))
                    );
                },
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(candidatePath));
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("same-named candidate", StringComparison.Ordinal)
                && entry.Message.Contains(
                    "could not be verified as another chapter's original",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains("NotOwned", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains(
                    "Refusing to delete upscaled chapter",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MovedOriginalConflictScopedPerSeries_AllowsOtherSeriesRelocation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var alpha = new Manga { PrimaryTitle = "Alpha", Library = library };
            var beta = new Manga { PrimaryTitle = "Beta", Library = library };
            beta.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Beta", Manga = beta });
            var alphaChapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Alpha", "Ch1.cbz"),
                Manga = alpha,
                IsUpscaled = false,
            };
            var oldBetaRelative = Path.Combine("Old Beta", "Ch1.cbz");
            var betaChapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = oldBetaRelative,
                Manga = beta,
                IsUpscaled = false,
            };
            alpha.Chapters.Add(alphaChapter);
            beta.Chapters.Add(betaChapter);
            library.MangaSeries.Add(alpha);
            library.MangaSeries.Add(beta);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string oldBetaPath = Path.Combine(notRoot, oldBetaRelative);
            string canonicalBetaPath = Path.Combine(notRoot, "Beta", "Ch1.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(oldBetaPath)!);
            await File.WriteAllTextAsync(oldBetaPath, "beta original bytes", ct);

            StubStatefulMetadata(path =>
                path.Contains("Alpha", StringComparison.Ordinal)
                    ? new ExtractedMetadata("Alpha", "Ch1", "1")
                    : new ExtractedMetadata("Beta", "Ch1", "1")
            );
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Chapter? alphaRow = await ctx
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(c => c.MangaId == alpha.Id, ct);
            Assert.NotNull(alphaRow);
            Assert.Equal(Path.Combine("Alpha", "Ch1.cbz"), alphaRow!.RelativePath);
            Assert.False(alphaRow.IsUpscaled);
            Chapter reloadedBeta = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.MangaId == beta.Id, ct);
            Assert.Equal(Path.Combine("Beta", "Ch1.cbz"), reloadedBeta.RelativePath);
            Assert.False(File.Exists(oldBetaPath));
            Assert.True(File.Exists(canonicalBetaPath));
            Assert.Equal("beta original bytes", await File.ReadAllTextAsync(canonicalBetaPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "none could be verified as owned by this series",
                    StringComparison.Ordinal
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Message.Contains("Relocated original chapter file", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains(
                    "moved original archive expected at",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_CompletedMutationEpoch_AdvancesLibraryVersionAndRefusesPreEpochSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original bytes", ct);

            StubStatefulMetadata(path =>
                string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(originalPath),
                    StringComparison.Ordinal
                )
                    ? new ExtractedMetadata("Wrong Series", "Ch1", "1")
                    : new ExtractedMetadata("Series", "Ch1", "1")
            );
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());

            long rootVersionBefore = MutationGateTestSupport.Version([notRoot]);
            long upscaledVersionBefore = MutationGateTestSupport.Version([upscaledRoot]);
            OriginalArchiveIndex preEpochNoLoader = OriginalArchiveIndex.FromSingleChapter(
                chapter,
                notRoot
            );
            OriginalArchiveIndex preEpochWithFreshLoader = OriginalArchiveIndex.FromSingleChapter(
                chapter,
                notRoot
            );
            Assert.Equal(rootVersionBefore, preEpochNoLoader.LibraryMutationVersion);
            Assert.Equal(rootVersionBefore, preEpochWithFreshLoader.LibraryMutationVersion);
            Assert.False(preEpochNoLoader.IsStale);
            Assert.False(preEpochWithFreshLoader.IsStale);

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(1, checker.MutationEpochCreateCount);
            Assert.True(MutationGateTestSupport.Version([notRoot]) > rootVersionBefore);
            Assert.True(MutationGateTestSupport.Version([upscaledRoot]) > upscaledVersionBefore);

            string victim1 = Path.Combine(notRoot, "Series", "Victim1.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(victim1)!);
            await File.WriteAllTextAsync(victim1, "victim one", ct);
            ArchiveDecision staleDecision = await ArchiveMutationBoundary.DeleteFileAsync(
                victim1,
                notRoot,
                logger,
                preEpochNoLoader,
                ownerChapterId: chapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: ct
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
            Assert.Contains(
                "predates a completed library-wide mutation",
                staleDecision.Reason,
                StringComparison.Ordinal
            );
            Assert.True(preEpochNoLoader.IsStale);
            Assert.True(File.Exists(victim1));
            Assert.Equal("victim one", await File.ReadAllTextAsync(victim1, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "predates a completed library-wide mutation",
                    StringComparison.Ordinal
                )
            );

            string victim2 = Path.Combine(notRoot, "Series", "Victim2.cbz");
            await File.WriteAllTextAsync(victim2, "victim two", ct);
            int freshLoaderCalls = 0;
            ArchiveDecision freshLoaderDecision = await ArchiveMutationBoundary.DeleteFileAsync(
                victim2,
                notRoot,
                logger,
                preEpochWithFreshLoader,
                ownerChapterId: chapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: ct,
                freshOriginalsLoader: _ =>
                {
                    Interlocked.Increment(ref freshLoaderCalls);
                    return Task.FromResult(
                        OriginalArchiveIndex.FromSingleChapter(chapter, notRoot)
                    );
                }
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, freshLoaderDecision.Action);
            Assert.Equal(1, freshLoaderCalls);
            Assert.False(File.Exists(victim2));
            Assert.True(preEpochWithFreshLoader.IsStale);

            OriginalArchiveIndex postEpoch = OriginalArchiveIndex.FromSingleChapter(
                chapter,
                notRoot
            );
            Assert.False(
                LibraryArchiveMutationGate.HasMutationVersionChanged(
                    postEpoch.LibraryMutationVersions
                )
            );
            Assert.True(MutationGateTestSupport.Version([notRoot]) > rootVersionBefore);
            Assert.False(postEpoch.IsStale);
            string victim3 = Path.Combine(notRoot, "Series", "Victim3.cbz");
            await File.WriteAllTextAsync(victim3, "victim three", ct);
            ArchiveDecision postEpochDecision = await ArchiveMutationBoundary.DeleteFileAsync(
                victim3,
                notRoot,
                logger,
                postEpoch,
                ownerChapterId: chapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: ct
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, postEpochDecision.Action);
            Assert.False(File.Exists(victim3));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_EpochDispose_MarksMutationVersionBeforeReleasingLibraryGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original bytes", ct);
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());

            OriginalArchiveIndex preEpochSnapshot = OriginalArchiveIndex.FromSingleChapter(
                chapter,
                notRoot
            );
            long versionBefore = MutationGateTestSupport.Version([notRoot]);
            long upscaledVersionBefore = MutationGateTestSupport.Version([upscaledRoot]);
            Assert.Equal(versionBefore, preEpochSnapshot.LibraryMutationVersion);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            Task<LibraryArchiveMutationLease>? waiterTask = null;
            bool epochCreatedBeforeWrite = false;
            bool gateHeldBeforeWrite = false;
            bool waiterQueuedDuringWrite = false;
            StubStatefulMetadata(
                path =>
                    string.Equals(
                        Path.GetFullPath(path),
                        Path.GetFullPath(originalPath),
                        StringComparison.Ordinal
                    )
                        ? new ExtractedMetadata("Wrong Series", "Ch1", "1")
                        : new ExtractedMetadata("Series", "Ch1", "1"),
                onWrite: _ =>
                {
                    epochCreatedBeforeWrite = checker.MutationEpochCreateCount == 1;
                    gateHeldBeforeWrite = LibraryArchiveMutationGate.IsTracked(notRoot);
                    waiterTask = LibraryArchiveMutationGate.AcquireAsync(
                        [notRoot, upscaledRoot],
                        ct
                    );
                    waiterQueuedDuringWrite =
                        LibraryArchiveMutationGate.ReferencesFor(notRoot) >= 2;
                }
            );

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.True(epochCreatedBeforeWrite);
            Assert.True(gateHeldBeforeWrite);
            Assert.NotNull(waiterTask);
            Assert.True(waiterQueuedDuringWrite);
            Assert.True(LibraryArchiveMutationGate.IsTracked(notRoot));

            LibraryArchiveMutationLease waiterLease = await waiterTask!.WaitAsync(
                TimeSpan.FromSeconds(5),
                ct
            );
            long versionObservedAfterGateRelease = MutationGateTestSupport.Version([notRoot]);
            Assert.True(versionObservedAfterGateRelease > versionBefore);
            Assert.True(MutationGateTestSupport.Version([upscaledRoot]) > upscaledVersionBefore);
            Assert.False(preEpochSnapshot.IsStale);
            waiterLease.Dispose();
            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));

            string victim = Path.Combine(notRoot, "Series", "Victim.cbz");
            await File.WriteAllTextAsync(victim, "victim bytes", ct);
            ArchiveDecision staleDecision = await ArchiveMutationBoundary.DeleteFileAsync(
                victim,
                notRoot,
                logger,
                preEpochSnapshot,
                ownerChapterId: chapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: ct
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
            Assert.Contains(
                "predates a completed library-wide mutation",
                staleDecision.Reason,
                StringComparison.Ordinal
            );
            Assert.True(preEpochSnapshot.IsStale);
            Assert.True(File.Exists(victim));
            Assert.Equal("victim bytes", await File.ReadAllTextAsync(victim, ct));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_OtherLibraryEpoch_DoesNotInvalidateFirstLibrarySnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string firstNotRoot = Path.Combine(temp, "origA");
            string firstUpscaledRoot = Path.Combine(temp, "upA");
            string secondNotRoot = Path.Combine(temp, "origB");
            string secondUpscaledRoot = Path.Combine(temp, "upB");
            Directory.CreateDirectory(firstNotRoot);
            Directory.CreateDirectory(firstUpscaledRoot);
            Directory.CreateDirectory(secondNotRoot);
            Directory.CreateDirectory(secondUpscaledRoot);
            var firstLibrary = new Library
            {
                Name = "LibA",
                NotUpscaledLibraryPath = firstNotRoot,
                UpscaledLibraryPath = firstUpscaledRoot,
            };
            var secondLibrary = new Library
            {
                Name = "LibB",
                NotUpscaledLibraryPath = secondNotRoot,
                UpscaledLibraryPath = secondUpscaledRoot,
            };
            var firstManga = new Manga { PrimaryTitle = "SeriesA", Library = firstLibrary };
            var secondManga = new Manga { PrimaryTitle = "SeriesB", Library = secondLibrary };
            var firstChapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("SeriesA", "Ch1.cbz"),
                Manga = firstManga,
                IsUpscaled = false,
            };
            var secondChapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("SeriesB", "Ch1.cbz"),
                Manga = secondManga,
                IsUpscaled = false,
            };
            firstManga.Chapters.Add(firstChapter);
            secondManga.Chapters.Add(secondChapter);
            firstLibrary.MangaSeries.Add(firstManga);
            secondLibrary.MangaSeries.Add(secondManga);
            ctx.Libraries.Add(firstLibrary);
            ctx.Libraries.Add(secondLibrary);
            await ctx.SaveChangesAsync(ct);

            string firstOriginalPath = Path.Combine(firstNotRoot, firstChapter.RelativePath);
            string secondOriginalPath = Path.Combine(secondNotRoot, secondChapter.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(firstOriginalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(secondOriginalPath)!);
            await File.WriteAllTextAsync(firstOriginalPath, "series a original", ct);
            await File.WriteAllTextAsync(secondOriginalPath, "series b original", ct);
            StubStatefulMetadata(path =>
                string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(secondOriginalPath),
                    StringComparison.Ordinal
                )
                    ? new ExtractedMetadata("Wrong Series", "Ch1", "1")
                    : new ExtractedMetadata(
                        path.Contains("SeriesB", StringComparison.Ordinal) ? "SeriesB" : "SeriesA",
                        "Ch1",
                        "1"
                    )
            );
            foreach (
                string root in new[]
                {
                    firstNotRoot,
                    firstUpscaledRoot,
                    secondNotRoot,
                    secondUpscaledRoot,
                }
            )
            {
                _chapterRecognition
                    .FindAllChaptersAt(root, null, Arg.Any<CancellationToken>())
                    .Returns(AsyncEnumerable.Empty<FoundChapter>());
            }

            long firstVersionBefore = MutationGateTestSupport.Version([firstNotRoot]);
            long secondVersionBefore = MutationGateTestSupport.Version([secondNotRoot]);
            OriginalArchiveIndex firstSnapshot = OriginalArchiveIndex.FromSingleChapter(
                firstChapter,
                firstNotRoot
            );
            OriginalArchiveIndex secondSnapshot = OriginalArchiveIndex.FromSingleChapter(
                secondChapter,
                secondNotRoot
            );
            Assert.Equal(firstVersionBefore, firstSnapshot.LibraryMutationVersion);
            Assert.Equal(secondVersionBefore, secondSnapshot.LibraryMutationVersion);
            Assert.NotEmpty(firstSnapshot.LibraryMutationVersions);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(secondLibrary, ct);

            Assert.True(changed);
            Assert.Equal(1, checker.MutationEpochCreateCount);
            Assert.Equal(firstVersionBefore, MutationGateTestSupport.Version([firstNotRoot]));
            Assert.True(MutationGateTestSupport.Version([secondNotRoot]) > secondVersionBefore);
            Assert.False(
                LibraryArchiveMutationGate.HasMutationVersionChanged(
                    firstSnapshot.LibraryMutationVersions
                )
            );
            Assert.True(
                LibraryArchiveMutationGate.HasMutationVersionChanged(
                    secondSnapshot.LibraryMutationVersions
                )
            );

            string firstVictim = Path.Combine(firstNotRoot, "SeriesA", "VictimA.cbz");
            await File.WriteAllTextAsync(firstVictim, "victim a", ct);
            ArchiveDecision firstDecision = await ArchiveMutationBoundary.DeleteFileAsync(
                firstVictim,
                firstNotRoot,
                logger,
                firstSnapshot,
                ownerChapterId: firstChapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: ct
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, firstDecision.Action);
            Assert.False(File.Exists(firstVictim));

            string secondVictim = Path.Combine(secondNotRoot, "SeriesB", "VictimB.cbz");
            await File.WriteAllTextAsync(secondVictim, "victim b", ct);
            ArchiveDecision secondDecision = await ArchiveMutationBoundary.DeleteFileAsync(
                secondVictim,
                secondNotRoot,
                logger,
                secondSnapshot,
                ownerChapterId: secondChapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: ct
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, secondDecision.Action);
            Assert.True(secondSnapshot.IsStale);
            Assert.True(File.Exists(secondVictim));

            OriginalArchiveIndex firstSnapshotAfterSecondEpoch =
                OriginalArchiveIndex.FromSingleChapter(firstChapter, firstNotRoot);
            Assert.True(MutationGateTestSupport.Version([firstNotRoot]) > firstVersionBefore);
            Assert.False(
                LibraryArchiveMutationGate.HasMutationVersionChanged(
                    firstSnapshotAfterSecondEpoch.LibraryMutationVersions
                )
            );
            LibraryArchiveMutationGate.MarkLibraryMutated([firstNotRoot]);
            Assert.True(MutationGateTestSupport.Version([firstNotRoot]) > firstVersionBefore);
            Assert.True(
                LibraryArchiveMutationGate.HasMutationVersionChanged(
                    firstSnapshotAfterSecondEpoch.LibraryMutationVersions
                )
            );
            string firstVictimAfterBump = Path.Combine(firstNotRoot, "SeriesA", "VictimA2.cbz");
            await File.WriteAllTextAsync(firstVictimAfterBump, "victim a2", ct);
            ArchiveDecision bumpedFirstDecision = await ArchiveMutationBoundary.DeleteFileAsync(
                firstVictimAfterBump,
                firstNotRoot,
                logger,
                firstSnapshotAfterSecondEpoch,
                ownerChapterId: firstChapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: ct
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, bumpedFirstDecision.Action);
            Assert.True(firstSnapshotAfterSecondEpoch.IsStale);
            Assert.True(File.Exists(firstVictimAfterBump));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckForOrphanedFiles_HealthyKnownGroups_NullProfile_SkipUpscalerJsonDetection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var foundOriginals = new List<FoundChapter>();
            var foundUpscaled = new List<FoundChapter>();
            for (int i = 1; i <= 2; i++)
            {
                string relative = Path.Combine("Series", $"Both{i}.cbz");
                string originalPath = Path.Combine(notRoot, relative);
                string upscaledPath = Path.Combine(upscaledRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                await File.WriteAllTextAsync(originalPath, $"both orig {i}", ct);
                await File.WriteAllTextAsync(upscaledPath, $"both up {i}", ct);
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Both{i}.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = true,
                        UpscalerProfile = null,
                    }
                );
                foundOriginals.Add(
                    new FoundChapter(
                        $"Both{i}.cbz",
                        relative,
                        ChapterStorageType.Cbz,
                        new ExtractedMetadata("Series", "Ch1", "1")
                    )
                );
                foundUpscaled.Add(
                    new FoundChapter(
                        $"Both{i}.cbz",
                        relative,
                        ChapterStorageType.Cbz,
                        new ExtractedMetadata("Series", "Ch1", "1")
                    )
                );
            }

            string origOnlyRelative = Path.Combine("Series", "Orig1.cbz");
            string origOnlyPath = Path.Combine(notRoot, origOnlyRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(origOnlyPath)!);
            await File.WriteAllTextAsync(origOnlyPath, "orig only", ct);
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = "Orig1.cbz",
                    RelativePath = origOnlyRelative,
                    Manga = manga,
                    IsUpscaled = false,
                }
            );
            foundOriginals.Add(
                new FoundChapter(
                    "Orig1.cbz",
                    origOnlyRelative,
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Series", "Ch1", "1")
                )
            );

            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(foundOriginals.ToAsyncEnumerable());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(foundUpscaled.ToAsyncEnumerable());
            _upscalerJsonHandling
                .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await InvokeCheckForOrphanedFilesAsync(
                checker,
                library,
                CreateScanCache(),
                ct
            );

            Assert.False(changed);
            Assert.Equal(
                3,
                await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
            );
            await _upscalerJsonHandling
                .DidNotReceive()
                .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
            await _metadata
                .DidNotReceive()
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
            Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
            for (int i = 1; i <= 2; i++)
            {
                string relative = Path.Combine("Series", $"Both{i}.cbz");
                Assert.Equal(
                    $"both orig {i}",
                    await File.ReadAllTextAsync(Path.Combine(notRoot, relative), ct)
                );
                Assert.Equal(
                    $"both up {i}",
                    await File.ReadAllTextAsync(Path.Combine(upscaledRoot, relative), ct)
                );
            }

            Assert.Equal("orig only", await File.ReadAllTextAsync(origOnlyPath, ct));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateOwnership_MultipleSeriesUnderSameScanCache_BuildsLibraryTitleSnapshotOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            await using ApplicationDbContext ctx = _db.CreateContext();
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var alpha = new Manga { PrimaryTitle = "Alpha", Library = library };
            var beta = new Manga { PrimaryTitle = "Beta", Library = library };
            foreach (string series in new[] { "Alpha", "Beta" })
            {
                for (int i = 1; i <= 3; i++)
                {
                    string relative = Path.Combine(series, $"Ch{i}.cbz");
                    string originalPath = Path.Combine(notRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                    await File.WriteAllTextAsync(originalPath, $"{series} orig {i}", ct);
                    var chapter = new Chapter
                    {
                        FileName = $"Ch{i}.cbz",
                        RelativePath = relative,
                        Manga = series == "Alpha" ? alpha : beta,
                        IsUpscaled = false,
                    };
                    if (series == "Alpha")
                    {
                        alpha.Chapters.Add(chapter);
                    }
                    else
                    {
                        beta.Chapters.Add(chapter);
                    }
                }
            }

            library.MangaSeries.Add(alpha);
            library.MangaSeries.Add(beta);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(ci =>
                {
                    string path = ci.Arg<string>();
                    string series = path.Contains(
                        Path.DirectorySeparatorChar + "Beta" + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal
                    )
                        ? "Beta"
                        : "Alpha";
                    return Task.FromResult(new ExtractedMetadata(series, "Ch1", "1"));
                });
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            LibraryScanCache scanCache = CreateScanCache();

            LibraryIntegrityChecker.CandidateOwnershipContext alphaOwnership =
                await InvokeLoadCandidateOwnershipContextAsync(
                    checker,
                    ctx,
                    library,
                    alpha,
                    [alpha.PrimaryTitle],
                    ct,
                    scanCache
                );
            Assert.Equal(1L, checker.CandidateOwnershipLibrarySnapshotBuildCount);
            LibraryIntegrityChecker.CandidateOwnershipContext betaOwnership =
                await InvokeLoadCandidateOwnershipContextAsync(
                    checker,
                    ctx,
                    library,
                    beta,
                    [beta.PrimaryTitle],
                    ct,
                    scanCache
                );
            Assert.Equal(1L, checker.CandidateOwnershipLibrarySnapshotBuildCount);
            await InvokeLoadCandidateOwnershipContextAsync(
                checker,
                ctx,
                library,
                alpha,
                [alpha.PrimaryTitle],
                ct,
                scanCache
            );
            Assert.Equal(1L, checker.CandidateOwnershipLibrarySnapshotBuildCount);

            Assert.False(alphaOwnership.IsUnverifiable);
            Assert.False(betaOwnership.IsUnverifiable);

            string alphaOwnCandidatePath = Path.Combine(notRoot, "Alpha", "New.cbz");
            LibraryIntegrityChecker.CandidateOwnershipResult ownUnderAlpha =
                await InvokeEvaluateCandidateOwnershipAsync(
                    checker,
                    alphaOwnership,
                    alphaOwnCandidatePath,
                    Path.Combine("Alpha", "New.cbz"),
                    null
                );
            Assert.True(ownUnderAlpha.IsOwned);
            Assert.Equal("None", ownUnderAlpha.Rejection.ToString());

            string betaCandidatePath = Path.Combine(notRoot, "Beta", "Other.cbz");
            LibraryIntegrityChecker.CandidateOwnershipResult otherUnderAlpha =
                await InvokeEvaluateCandidateOwnershipAsync(
                    checker,
                    alphaOwnership,
                    betaCandidatePath,
                    Path.Combine("Beta", "Other.cbz"),
                    null
                );
            Assert.False(otherUnderAlpha.IsOwned);
            Assert.Equal("ConflictingOwnership", otherUnderAlpha.Rejection.ToString());

            LibraryIntegrityChecker.CandidateOwnershipResult ownUnderBeta =
                await InvokeEvaluateCandidateOwnershipAsync(
                    checker,
                    betaOwnership,
                    betaCandidatePath,
                    Path.Combine("Beta", "Other.cbz"),
                    null
                );
            Assert.True(ownUnderBeta.IsOwned);
            Assert.Equal("None", ownUnderBeta.Rejection.ToString());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_ManyMissingChapters_CandidateOwnershipSnapshotBoundedAndIndependentOfCount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var snapshotBuildCounts = new List<long>();
            foreach (int missingCount in new[] { 2, 8 })
            {
                string caseDir = Path.Combine(temp, $"case-{missingCount}");
                string notRoot = Path.Combine(caseDir, "orig");
                string upscaledRoot = Path.Combine(caseDir, "up");
                Directory.CreateDirectory(notRoot);
                Directory.CreateDirectory(upscaledRoot);
                await using ApplicationDbContext seed = _db.CreateContext();
                var library = new Library
                {
                    Name = $"Lib{missingCount}",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                };
                var alpha = new Manga { PrimaryTitle = $"Alpha{missingCount}", Library = library };
                var beta = new Manga { PrimaryTitle = $"Beta{missingCount}", Library = library };
                for (int i = 1; i <= missingCount; i++)
                {
                    Manga owner = i % 2 == 0 ? beta : alpha;
                    owner.Chapters.Add(
                        new Chapter
                        {
                            FileName = $"Ch{i}.cbz",
                            RelativePath = Path.Combine(owner.PrimaryTitle, $"Ch{i}.cbz"),
                            Manga = owner,
                            IsUpscaled = false,
                        }
                    );
                }

                library.MangaSeries.Add(alpha);
                library.MangaSeries.Add(beta);
                seed.Libraries.Add(library);
                await seed.SaveChangesAsync(ct);
                int libraryId = library.Id;
                _chapterRecognition
                    .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                    .Returns(AsyncEnumerable.Empty<FoundChapter>());
                _chapterRecognition
                    .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                    .Returns(AsyncEnumerable.Empty<FoundChapter>());
                StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
                await using ApplicationDbContext scanContext = _db.CreateContext();
                var logger = new CapturingLogger<LibraryIntegrityChecker>();
                LibraryIntegrityChecker checker = CreateChecker(
                    scanContext,
                    new GenericFileSystem(),
                    logger
                );

                bool changed = await checker.CheckIntegrity(library, ct);

                Assert.True(changed);
                Assert.Equal(
                    0,
                    await scanContext.Chapters.CountAsync(c => c.Manga.LibraryId == libraryId, ct)
                );
                Assert.Equal(1, checker.MutationEpochCreateCount);
                Assert.InRange(checker.CandidateOwnershipLibrarySnapshotBuildCount, 1L, 2L);
                snapshotBuildCounts.Add(checker.CandidateOwnershipLibrarySnapshotBuildCount);
            }

            Assert.Equal(snapshotBuildCounts[0], snapshotBuildCounts[1]);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private sealed class CancelOnChapterDeleteSaveInterceptor(CancellationTokenSource cancellation)
        : SaveChangesInterceptor
    {
        private int _triggerCount;

        public int TriggerCount => Volatile.Read(ref _triggerCount);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                eventData.Context is not null
                && eventData
                    .Context.ChangeTracker.Entries<Chapter>()
                    .Any(entry => entry.State == EntityState.Deleted)
            )
            {
                Interlocked.Increment(ref _triggerCount);
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class InvalidatingCommandInterceptor(Action<string> onCommand)
        : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            onCommand(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            onCommand(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private static async Task<bool> BytesUnchangedAsync(
        string path,
        byte[] expectedBytes,
        CancellationToken cancellationToken
    )
    {
        byte[] currentBytes = await File.ReadAllBytesAsync(path, cancellationToken);
        return expectedBytes.AsSpan().SequenceEqual(currentBytes);
    }

    private static void AssertReadableCbz(
        string path,
        string expectedPageContent,
        string expectedSeries
    )
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        ZipArchiveEntry? page = archive.GetEntry("001.png");
        ZipArchiveEntry? comicInfo = archive.GetEntry("ComicInfo.xml");
        Assert.NotNull(page);
        Assert.NotNull(comicInfo);
        using (Stream pageStream = page!.Open())
        using (var pageReader = new StreamReader(pageStream))
        {
            Assert.Equal(expectedPageContent, pageReader.ReadToEnd());
        }

        using (Stream infoStream = comicInfo!.Open())
        using (var infoReader = new StreamReader(infoStream))
        {
            Assert.True(
                infoReader
                    .ReadToEnd()
                    .Contains($"<Series>{expectedSeries}</Series>", StringComparison.Ordinal),
                $"ComicInfo.xml in '{path}' must contain series '{expectedSeries}'."
            );
        }
    }

    private const string ValidComicInfoXml =
        "<ComicInfo><Series>Series</Series><Title>Chapter 1</Title><Number>1</Number></ComicInfo>";

    private static void CreateCbz(string path, params (string Name, byte[] Content)[] entries)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            entryStream.Write(content);
        }
    }

    private static void PatchCentralDirectoryCrc(string archivePath, string entryName)
    {
        byte[] bytes = File.ReadAllBytes(archivePath);
        for (int i = 0; i + 46 <= bytes.Length; i++)
        {
            if (
                bytes[i] != 0x50
                || bytes[i + 1] != 0x4B
                || bytes[i + 2] != 0x01
                || bytes[i + 3] != 0x02
            )
            {
                continue;
            }

            int nameLength = bytes[i + 28] | (bytes[i + 29] << 8);
            int extraLength = bytes[i + 30] | (bytes[i + 31] << 8);
            int commentLength = bytes[i + 32] | (bytes[i + 33] << 8);
            if (i + 46 + nameLength > bytes.Length)
            {
                continue;
            }

            string name = Encoding.UTF8.GetString(bytes, i + 46, nameLength);
            if (name == entryName)
            {
                uint crc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i + 16, 4));
                crc ^= 0xFFFFFFFFu;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i + 16, 4), crc);
                File.WriteAllBytes(archivePath, bytes);
                return;
            }

            i += 45 + nameLength + extraLength + commentLength;
        }

        throw new InvalidOperationException(
            $"central directory entry '{entryName}' was not found in '{archivePath}'"
        );
    }

    private const string SupersededValidUpscalerJson =
        "{\"name\":\"test\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":80}";

    private const string SupersededAvifUpscalerJson =
        "{\"name\":\"test\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":0,\"quality\":80}";

    private static MetadataHandlingService CreateRealMetadataHandling() =>
        new(NullLogger<MetadataHandlingService>.Instance, new GenericFileSystem());

    private static byte[] SupersededComicInfoBytes(string series, string title, string number) =>
        Encoding.UTF8.GetBytes(
            $"<ComicInfo><Series>{series}</Series><Title>{title}</Title><Number>{number}</Number></ComicInfo>"
        );

    private static byte[] SupersededUpscalerMarkerBytes() =>
        Encoding.UTF8.GetBytes(SupersededValidUpscalerJson);

    private static byte[] SupersededAvifUpscalerMarkerBytes() =>
        Encoding.UTF8.GetBytes(SupersededAvifUpscalerJson);

    private static byte[] SupersededPngPage(byte fill) =>
        StructuralImageFixtures.Valid(".png", fill);

    private static byte[] SupersededJpegPage(byte fill) =>
        StructuralImageFixtures.Valid(".jpg", fill);

    private static byte[] SupersededAvifPage(byte fill) =>
        StructuralImageFixtures.Valid(".avif", fill);

    private static void WriteSupersededCanonicalOriginalArchive(
        string path,
        string series = "New Title"
    )
    {
        byte[] p1 = SupersededPngPage(1);
        byte[] p2 = SupersededPngPage(2);
        CreateCbz(
            path,
            ("ComicInfo.xml", SupersededComicInfoBytes(series, "Chapter 1", "1")),
            ("001.png", p1),
            ("002.png", p2)
        );
    }

    private static void WriteSupersededCanonicalTargetArchive(string path)
    {
        byte[] p1 = SupersededPngPage(11);
        byte[] p2 = SupersededPngPage(12);
        CreateCbz(
            path,
            ("ComicInfo.xml", SupersededComicInfoBytes("New Title", "Chapter 1", "1")),
            ("upscaler.json", SupersededUpscalerMarkerBytes()),
            ("001.png", p1),
            ("002.png", p2)
        );
    }

    private static byte[] WriteSupersededOldTitleOrphanArchiveAndRead(string path, string series)
    {
        byte[] p1 = SupersededPngPage(21);
        byte[] p2 = SupersededPngPage(22);
        CreateCbz(
            path,
            ("ComicInfo.xml", SupersededComicInfoBytes(series, "Chapter 1", "1")),
            ("upscaler.json", SupersededUpscalerMarkerBytes()),
            ("001.png", p1),
            ("002.png", p2)
        );
        return File.ReadAllBytes(path);
    }

    private static string[] GetDeleteQuarantineTempFiles(string root) =>
        Directory.Exists(root)
            ? Directory.GetFiles(root, ".miwu-delete-*.tmp", SearchOption.AllDirectories)
            : [];

    private static bool HasWarningStartingWith(
        CapturingLogger<LibraryIntegrityChecker> logger,
        string prefix,
        params string[] fragments
    ) =>
        logger.Entries.Any(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.StartsWith(prefix, StringComparison.Ordinal)
            && fragments.All(fragment => entry.Message.Contains(fragment, StringComparison.Ordinal))
        );

    private static bool HasLogEntry(
        CapturingLogger<LibraryIntegrityChecker> logger,
        LogLevel level,
        params string[] fragments
    ) =>
        logger.Entries.Any(entry =>
            entry.Level == level
            && fragments.All(fragment => entry.Message.Contains(fragment, StringComparison.Ordinal))
        );

    private sealed class SupersededOrphanLayout : IDisposable
    {
        public required string Temp { get; init; }
        public required Library Library { get; init; }
        public required Manga Manga { get; init; }
        public required Chapter Chapter { get; init; }
        public required string NotRoot { get; init; }
        public required string UpscaledRoot { get; init; }
        public required string OriginalPath { get; init; }
        public required string CanonicalUpscaledPath { get; init; }
        public required string OldTitleDirectory { get; init; }
        public required string OrphanPath { get; init; }
        public required string CanonicalRelative { get; init; }
        public required string OrphanRelative { get; init; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Temp))
                {
                    Directory.Delete(Temp, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private async Task<SupersededOrphanLayout> SetupSupersededOrphanAsync(
        ApplicationDbContext ctx,
        bool chapterMarkedUpscaled = true,
        string? orphanRelativePath = null,
        string orphanSeries = "Old Title",
        bool orphanUnderNotUpscaledRoot = false,
        bool createOrphan = true,
        bool includeUnrelatedFileInOldDirectory = false,
        bool addSecondChapterWithSameFileName = false,
        bool addSecondMangaWithOldTitle = false
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        orphanRelativePath ??= Path.Combine("Old Title", "Ch1.cbz");
        string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
        string temp = Directory.CreateTempSubdirectory().FullName;
        string notRoot = Path.Combine(temp, "orig");
        string upscaledRoot = Path.Combine(temp, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);

        string originalPath = Path.Combine(notRoot, canonicalRelative);
        string canonicalUpscaledPath = Path.Combine(upscaledRoot, canonicalRelative);
        string orphanRoot = orphanUnderNotUpscaledRoot ? notRoot : upscaledRoot;
        string orphanPath = Path.Combine(orphanRoot, orphanRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaledPath)!);
        if (createOrphan)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(orphanPath)!);
        }

        WriteSupersededCanonicalOriginalArchive(originalPath);
        WriteSupersededCanonicalTargetArchive(canonicalUpscaledPath);
        if (createOrphan)
        {
            WriteSupersededOldTitleOrphanArchiveAndRead(orphanPath, orphanSeries);
        }

        string oldTitleDirectory = Path.GetDirectoryName(orphanPath)!;
        if (includeUnrelatedFileInOldDirectory)
        {
            await File.WriteAllTextAsync(
                Path.Combine(oldTitleDirectory, "keep.txt"),
                "unrelated",
                ct
            );
        }

        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "New Title", Library = library };
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
        string fileName = Path.GetFileName(orphanRelativePath);
        var chapter = new Chapter
        {
            FileName = fileName,
            RelativePath = canonicalRelative,
            Manga = manga,
            IsUpscaled = chapterMarkedUpscaled,
        };
        manga.Chapters.Add(chapter);
        if (addSecondChapterWithSameFileName)
        {
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = fileName,
                    RelativePath = Path.Combine("New Title", "Side", fileName),
                    Manga = manga,
                    IsUpscaled = false,
                }
            );
        }

        library.MangaSeries.Add(manga);
        if (addSecondMangaWithOldTitle)
        {
            library.MangaSeries.Add(new Manga { PrimaryTitle = "Old Title", Library = library });
        }

        ctx.Libraries.Add(library);
        await ctx.SaveChangesAsync(ct);

        var foundOrphan = new FoundChapter(
            fileName,
            orphanRelativePath,
            ChapterStorageType.Cbz,
            new ExtractedMetadata(orphanSeries, "Chapter 1", "1")
        );
        if (orphanUnderNotUpscaledRoot)
        {
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(new[] { foundOrphan }.ToAsyncEnumerable());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
        }
        else
        {
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(new[] { foundOrphan }.ToAsyncEnumerable());
        }
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

        return new SupersededOrphanLayout
        {
            Temp = temp,
            Library = library,
            Manga = manga,
            Chapter = chapter,
            NotRoot = notRoot,
            UpscaledRoot = upscaledRoot,
            OriginalPath = originalPath,
            CanonicalUpscaledPath = canonicalUpscaledPath,
            OldTitleDirectory = oldTitleDirectory,
            OrphanPath = orphanPath,
            CanonicalRelative = canonicalRelative,
            OrphanRelative = orphanRelativePath,
        };
    }

    private void WriteSupersededTargetVerificationFailure(
        SupersededOrphanLayout layout,
        string failureCase
    )
    {
        byte[] p1 = SupersededPngPage(11);
        byte[] p2 = SupersededPngPage(12);
        byte[] marker = SupersededUpscalerMarkerBytes();
        byte[] canonicalComicInfo = SupersededComicInfoBytes("New Title", "Chapter 1", "1");
        switch (failureCase)
        {
            case "corrupt":
                File.WriteAllBytes(
                    layout.CanonicalUpscaledPath,
                    "definitely not a zip archive"u8.ToArray()
                );
                break;
            case "missingComicInfo":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", p2)
                );
                break;
            case "unownedSeries":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    (
                        "ComicInfo.xml",
                        SupersededComicInfoBytes("Unrelated Series", "Chapter 1", "1")
                    ),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", p2)
                );
                break;
            case "titleMismatch":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", SupersededComicInfoBytes("New Title", "Chapter 2", "1")),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", p2)
                );
                break;
            case "numberMismatch":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", SupersededComicInfoBytes("New Title", "Chapter 1", "2")),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", p2)
                );
                break;
            case "pageStemsMismatch":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("003.png", p2)
                );
                break;
            case "duplicatePageStem":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("001.jpg", p2)
                );
                break;
            case "invalidPageStem":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("   .png", p2)
                );
                break;
            case "zeroLengthPages":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", []),
                    ("002.png", [])
                );
                break;
            case "zeroLengthPageBesideValid":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", [])
                );
                break;
            case "corruptPageBesideValid":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", [0x00, 0x01, 0x02, 0x03, 0x04])
                );
                break;
            case "truncatedHeaderBesideValid":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", p2[..4])
                );
                break;
            case "headerOnlyPng":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", StructuralImageFixtures.HeaderOnly(".png"))
                );
                break;
            case "headerOnlyJpeg":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.jpg", StructuralImageFixtures.HeaderOnly(".jpg"))
                );
                break;
            case "headerOnlyBmp":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.bmp", StructuralImageFixtures.HeaderOnly(".bmp"))
                );
                break;
            case "headerOnlyWebp":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.webp", StructuralImageFixtures.HeaderOnly(".webp"))
                );
                break;
            case "headerOnlyAvif":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.avif", StructuralImageFixtures.HeaderOnly(".avif"))
                );
                break;
            case "truncatedMidPayload":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", StructuralImageFixtures.TruncatedMidPayload(".png", 2))
                );
                break;
            case "crcMismatchTarget":
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker),
                    ("001.png", p1),
                    ("002.png", p2)
                );
                PatchCentralDirectoryCrc(layout.CanonicalUpscaledPath, "001.png");
                break;
            case "onlyNonImageEntries":
                CreateCbz(layout.OriginalPath, ("ComicInfo.xml", canonicalComicInfo));
                CreateCbz(
                    layout.CanonicalUpscaledPath,
                    ("ComicInfo.xml", canonicalComicInfo),
                    ("upscaler.json", marker)
                );
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(failureCase));
        }
    }

    private void WriteSupersededTargetMarkerFailure(
        SupersededOrphanLayout layout,
        string failureCase
    )
    {
        byte[] p1 = SupersededPngPage(11);
        byte[] p2 = SupersededPngPage(12);
        byte[] comicInfo = SupersededComicInfoBytes("New Title", "Chapter 1", "1");
        var entries = new List<(string Name, byte[] Content)> { ("ComicInfo.xml", comicInfo) };
        string? marker = failureCase switch
        {
            "missing" => null,
            "malformed" => "{not valid json",
            "invalidMethod" =>
                "{\"name\":\"test\",\"upscalerMethod\":999,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":80}",
            "invalidScaling" =>
                "{\"name\":\"test\",\"upscalerMethod\":0,\"scalingFactor\":0,\"compressionFormat\":1,\"quality\":80}",
            "invalidCompression" =>
                "{\"name\":\"test\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":999,\"quality\":80}",
            "negativeQuality" =>
                "{\"name\":\"test\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":-1}",
            "emptyName" =>
                "{\"name\":\"\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":80}",
            _ => throw new ArgumentOutOfRangeException(nameof(failureCase)),
        };
        if (marker is not null)
        {
            entries.Add(("upscaler.json", Encoding.UTF8.GetBytes(marker)));
        }
        entries.Add(("001.png", p1));
        entries.Add(("002.png", p2));
        CreateCbz(layout.CanonicalUpscaledPath, entries.ToArray());
    }

    private void WriteSupersededTargetMarkerAndCorruptPageFailure(
        SupersededOrphanLayout layout,
        string failureCase
    )
    {
        byte[] p1 = SupersededPngPage(11);
        byte[] comicInfo = SupersededComicInfoBytes("New Title", "Chapter 1", "1");
        var entries = new List<(string Name, byte[] Content)> { ("ComicInfo.xml", comicInfo) };
        string? marker = failureCase switch
        {
            "missing" => null,
            "malformed" => "{not valid json",
            "invalidMethod" =>
                "{\"name\":\"test\",\"upscalerMethod\":999,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":80}",
            _ => throw new ArgumentOutOfRangeException(nameof(failureCase)),
        };
        if (marker is not null)
        {
            entries.Add(("upscaler.json", Encoding.UTF8.GetBytes(marker)));
        }

        entries.Add(("001.png", p1));
        entries.Add(("002.png", StructuralImageFixtures.TruncatedMidPayload(".png", 12)));
        CreateCbz(layout.CanonicalUpscaledPath, entries.ToArray());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MissingBatchRootLostAfterFilenameMapValidation_PreservesRowAndUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);
            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                AfterMissingCommitFilenameMapValidation = () =>
                    Directory.Delete(notRoot, recursive: true),
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing to commit missing chapter removals",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MissingBatchPolicyRefusalAfterFilenameMapValidation_PreservesRowAndUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);
            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                AfterMissingCommitFilenameMapValidation = () =>
                    library.UpscaledLibraryPath = library.NotUpscaledLibraryPath,
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing to commit missing chapter removals",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MissingBatchNullUpscaledRootLostAfterFilenameMapValidation_PreservesRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            Directory.CreateDirectory(notRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = null,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                AfterMissingCommitFilenameMapValidation = () =>
                    Directory.Delete(notRoot, recursive: true),
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing to commit missing chapter removals",
                    StringComparison.Ordinal
                )
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MissingBatchRootLostBeforeRowRemoval_PreservesRowAndUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);
            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            long versionBefore = MutationGateTestSupport.Version([notRoot, upscaledRoot]);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMissingChapterRowRemoval = _ => Directory.Delete(notRoot, recursive: true),
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("upscaled bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.Equal(versionBefore, MutationGateTestSupport.Version([notRoot, upscaledRoot]));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing missing chapter removal",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(
                    "Preserving this and all remaining chapter rows and upscaled archives.",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MissingBatchNullUpscaledRootLostBeforeRowRemoval_PreservesRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            Directory.CreateDirectory(notRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = null,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            long versionBefore = MutationGateTestSupport.Version([notRoot]);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMissingChapterRowRemoval = _ => Directory.Delete(notRoot, recursive: true),
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.False(reloaded.IsUpscaled);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
            Assert.Equal(versionBefore, MutationGateTestSupport.Version([notRoot]));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing missing chapter removal",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(
                    "Preserving this and all remaining chapter rows and upscaled archives.",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MissingChapterRowRemovalCanceled_PreservesRowAndUpscaledWithoutErrorLog()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var interceptor = new CancelOnChapterDeleteSaveInterceptor(cancellation);
        DbContextOptions<ApplicationDbContext> options = _db.CreateOptions(builder =>
            builder.AddInterceptors(interceptor)
        );
        var factory = new OptionsDbContextFactory(options);
        await using (ApplicationDbContext schema = factory.CreateDbContext())
        {
            await schema.Database.EnsureCreatedAsync(ct);
        }

        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            byte[] upscaledBytes = Encoding.UTF8.GetBytes("upscaled bytes");
            await File.WriteAllBytesAsync(upscaledPath, upscaledBytes, ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);
            int chapterId = chapter.Id;

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                factory: factory
            );

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                checker.CheckIntegrity(library, cancellation.Token)
            );

            Assert.Equal(1, interceptor.TriggerCount);
            Assert.Equal(1, await ctx.Chapters.CountAsync(c => c.Id == chapterId, ct));
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapterId, ct);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("Failed to remove chapter", StringComparison.Ordinal)
                || entry.Message.Contains("from database", StringComparison.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MissingBatchRefusalAfterFirstRowRemoval_PreservesRemainingRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const int missingCount = 4;
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapters = new List<Chapter>();
            var expectedUpscaledBytes = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 1; i <= missingCount; i++)
            {
                string relative = Path.Combine("Series", $"Ch{i}.cbz");
                string upscaledPath = Path.Combine(upscaledRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                string upscaledBytes = $"upscaled {i}";
                expectedUpscaledBytes[relative] = upscaledBytes;
                await File.WriteAllTextAsync(upscaledPath, upscaledBytes, ct);
                var chapter = new Chapter
                {
                    FileName = $"Ch{i}.cbz",
                    RelativePath = relative,
                    Manga = manga,
                    IsUpscaled = true,
                };
                chapters.Add(chapter);
                manga.Chapters.Add(chapter);
            }

            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);
            chapters = await ctx.Chapters.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
            Chapter firstChapter = chapters[0];
            List<Chapter> expectedRemaining = chapters.Skip(1).ToList();
            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            int hookCalls = 0;
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMissingChapterRowRemoval = _ =>
                {
                    if (Interlocked.Increment(ref hookCalls) == 2)
                    {
                        library.UpscaledLibraryPath = library.NotUpscaledLibraryPath;
                    }
                },
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(2, hookCalls);
            List<Chapter> remaining = await ctx
                .Chapters.AsNoTracking()
                .OrderBy(c => c.Id)
                .ToListAsync(ct);
            Assert.Equal(
                expectedRemaining.Select(c => c.Id).ToArray(),
                remaining.Select(c => c.Id).ToArray()
            );
            Assert.DoesNotContain(remaining, c => c.Id == firstChapter.Id);
            Assert.False(File.Exists(Path.Combine(upscaledRoot, firstChapter.RelativePath)));
            foreach (Chapter preserved in remaining)
            {
                string preservedPath = Path.Combine(upscaledRoot, preserved.RelativePath);
                Assert.True(preserved.IsUpscaled);
                Assert.True(File.Exists(preservedPath));
                Assert.Equal(
                    expectedUpscaledBytes[preserved.RelativePath],
                    await File.ReadAllTextAsync(preservedPath, ct)
                );
            }
            Assert.Equal(
                1,
                logger.Entries.Count(entry =>
                    entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
                )
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing missing chapter removal",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(
                    "Preserving this and all remaining chapter rows and upscaled archives.",
                    StringComparison.Ordinal
                )
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_ManyMissingUpscaledChapters_MovedOriginalRowEvaluationsBounded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const int missingCount = 12;
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            for (int i = 1; i <= missingCount; i++)
            {
                string relative = Path.Combine("Series", $"Ch{i}.cbz");
                string upscaledPath = Path.Combine(upscaledRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                await File.WriteAllTextAsync(upscaledPath, $"upscaled {i}", ct);
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Ch{i}.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = true,
                    }
                );
            }

            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);
            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
            Assert.Empty(Directory.EnumerateFiles(upscaledRoot, "*", SearchOption.AllDirectories));
            Assert.Equal(1, checker.MutationEpochCreateCount);
            // Counts fresh epoch index loads: exactly one for the single reused batch here.
            // Cached-index republication reloads after a commit are separate, bounded and not
            // included in MutationEpochOriginalIndexLoadCount.
            Assert.Equal(1L, checker.MutationEpochOriginalIndexLoadCount);
            Assert.InRange(checker.MutationEpochFilenameMapBuildCount, 0L, 2L);
            Assert.InRange(checker.MovedOriginalConflictRowEvaluationCount, 0, missingCount * 2L);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_ManyMissingChapters_ReadQueriesBoundedAndWritesScaleLinearly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new CountingCommandInterceptor();
        DbContextOptions<ApplicationDbContext> options = _db.CreateOptions(builder =>
            builder.AddInterceptors(interceptor)
        );
        var factory = new OptionsDbContextFactory(options);
        await using (ApplicationDbContext schema = factory.CreateDbContext())
        {
            await schema.Database.EnsureCreatedAsync(ct);
        }

        async Task<(int SelectCount, int WriteCount)> RunMissingCountAsync(int missingCount)
        {
            string temp = Directory.CreateTempSubdirectory().FullName;
            try
            {
                string notRoot = Path.Combine(temp, "orig");
                string upscaledRoot = Path.Combine(temp, "up");
                Directory.CreateDirectory(notRoot);
                Directory.CreateDirectory(upscaledRoot);
                var library = new Library
                {
                    Name = $"Lib{missingCount}",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                };
                var manga = new Manga { PrimaryTitle = $"Series{missingCount}", Library = library };
                for (int i = 1; i <= missingCount; i++)
                {
                    manga.Chapters.Add(
                        new Chapter
                        {
                            FileName = $"Ch{i}.cbz",
                            RelativePath = Path.Combine($"Series{missingCount}", $"Ch{i}.cbz"),
                            Manga = manga,
                            IsUpscaled = false,
                        }
                    );
                }

                library.MangaSeries.Add(manga);
                await using (ApplicationDbContext seed = factory.CreateDbContext())
                {
                    seed.Libraries.Add(library);
                    await seed.SaveChangesAsync(ct);
                }

                StubStatefulMetadata(_ => new ExtractedMetadata(
                    $"Series{missingCount}",
                    "Ch1",
                    "1"
                ));
                _chapterRecognition
                    .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                    .Returns(AsyncEnumerable.Empty<FoundChapter>());
                _chapterRecognition
                    .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                    .Returns(AsyncEnumerable.Empty<FoundChapter>());
                var logger = new CapturingLogger<LibraryIntegrityChecker>();
                await using ApplicationDbContext ctx = factory.CreateDbContext();
                LibraryIntegrityChecker checker = CreateChecker(
                    ctx,
                    new GenericFileSystem(),
                    logger,
                    factory: factory
                );
                checker.TestHooks = new LibraryIntegrityCheckerTestHooks
                {
                    BeforeMissingCommitValidation = interceptor.Reset,
                };

                bool changed = await checker.CheckIntegrity(library, ct);

                Assert.True(changed);
                Assert.Equal(
                    0,
                    await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
                );
                int selectCount = interceptor.Commands.Count(command =>
                    command.TrimStart().StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase)
                );
                int writeCount = interceptor.Commands.Count(command =>
                {
                    string trimmed = command.TrimStart();
                    return trimmed.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
                        || trimmed.StartsWith("INSERT ", StringComparison.OrdinalIgnoreCase)
                        || trimmed.StartsWith("UPDATE ", StringComparison.OrdinalIgnoreCase);
                });
                return (selectCount, writeCount);
            }
            finally
            {
                Directory.Delete(temp, recursive: true);
            }
        }

        (int SelectCount, int WriteCount) small = await RunMissingCountAsync(3);
        (int SelectCount, int WriteCount) large = await RunMissingCountAsync(12);
        Assert.Equal(small.SelectCount, large.SelectCount);
        // Row removals save one DELETE per removed chapter; only reads are bounded independent
        // of the missing-chapter count.
        Assert.Equal(12 - 3, large.WriteCount - small.WriteCount);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MutationsBetweenBatches_ReleaseGateAndKeepEpochCurrent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "original chapter bytes", ct);
            await File.WriteAllTextAsync(upscaledPath, "upscaled chapter bytes", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            var state = new ConcurrentDictionary<string, ExtractedMetadata>(StringComparer.Ordinal);
            state[NormalizePath(originalPath)] = new ExtractedMetadata("Wrong Series", "Ch1", "1");
            state[NormalizePath(upscaledPath)] = new ExtractedMetadata("Wrong Series", "Ch1", "1");
            Task<LibraryArchiveMutationLease>? waiterTask = null;
            int writes = 0;
            bool waiterQueuedDuringWrite = false;
            bool gateHeldDuringWrite = false;
            int analysisCallbackRan = 0;
            int initialAnalysisGateProbeRan = 0;

            async Task<ExtractedMetadata> ReadMetadataAsync(string path)
            {
                if (
                    Volatile.Read(ref writes) == 0
                    && Interlocked.Exchange(ref initialAnalysisGateProbeRan, 1) == 0
                )
                {
                    long versionBeforeProbe = MutationGateTestSupport.Version([
                        notRoot,
                        upscaledRoot,
                    ]);
                    LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch([
                        notRoot,
                        upscaledRoot,
                    ]);
                    Assert.NotNull(batch);
                    batch.Dispose();
                    Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
                    Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(notRoot));
                    Assert.Equal(
                        versionBeforeProbe,
                        MutationGateTestSupport.Version([notRoot, upscaledRoot])
                    );
                }

                if (
                    string.Equals(
                        NormalizePath(path),
                        NormalizePath(upscaledPath),
                        StringComparison.Ordinal
                    )
                    && Volatile.Read(ref writes) >= 1
                    && Interlocked.Exchange(ref analysisCallbackRan, 1) == 0
                )
                {
                    Assert.NotNull(waiterTask);
                    LibraryArchiveMutationLease waiterLease = await waiterTask!.WaitAsync(
                        TimeSpan.FromSeconds(5),
                        ct
                    );
                    try
                    {
                        Assert.True(LibraryArchiveMutationGate.IsTracked(notRoot));
                    }
                    finally
                    {
                        waiterLease.Dispose();
                    }

                    Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
                    Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(notRoot));
                }

                return state.TryGetValue(NormalizePath(path), out ExtractedMetadata? current)
                    ? current
                    : new ExtractedMetadata("Series", "Ch1", "1");
            }

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(ci => ReadMetadataAsync(ci.Arg<string>()));
            _metadata
                .ReadComicInfoAsync(Arg.Any<string>())
                .Returns(async ci => new ComicInfoReadResult(
                    true,
                    await ReadMetadataAsync(ci.Arg<string>())
                ));
            _metadata
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
                .Returns(ci =>
                {
                    string path = ci.ArgAt<string>(0);
                    int count = Interlocked.Increment(ref writes);
                    if (count == 1)
                    {
                        gateHeldDuringWrite = LibraryArchiveMutationGate.IsTracked(notRoot);
                        waiterTask = LibraryArchiveMutationGate.AcquireAsync(
                            [notRoot, upscaledRoot],
                            ct
                        );
                        waiterQueuedDuringWrite =
                            LibraryArchiveMutationGate.ReferencesFor(notRoot) >= 2;
                    }

                    state[NormalizePath(path)] = ci.ArgAt<ExtractedMetadata>(1);
                    return Task.CompletedTask;
                });
            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            long versionBefore = MutationGateTestSupport.Version([notRoot]);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.True(gateHeldDuringWrite);
            Assert.True(waiterQueuedDuringWrite);
            Assert.Equal(1, Volatile.Read(ref analysisCallbackRan));
            Assert.Equal(1, Volatile.Read(ref initialAnalysisGateProbeRan));
            Assert.Equal(2, Volatile.Read(ref writes));
            Assert.Equal(1, checker.MutationEpochCreateCount);
            // Counts fresh epoch index loads: exactly one for the single reused batch here.
            // Cached-index republication reloads after a commit are separate, bounded and not
            // included in MutationEpochOriginalIndexLoadCount.
            Assert.Equal(1L, checker.MutationEpochOriginalIndexLoadCount);
            Assert.True(MutationGateTestSupport.Version([notRoot]) > versionBefore);
            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_ExternalBoundaryMutationBetweenBatches_ForcesFreshReloadAndStaleSnapshotRefusal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "original chapter bytes", ct);
            await File.WriteAllTextAsync(upscaledPath, "upscaled chapter bytes", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            var state = new ConcurrentDictionary<string, ExtractedMetadata>(StringComparer.Ordinal);
            state[NormalizePath(originalPath)] = new ExtractedMetadata("Wrong Series", "Ch1", "1");
            state[NormalizePath(upscaledPath)] = new ExtractedMetadata("Wrong Series", "Ch1", "1");
            int writes = 0;
            int externalMutationRan = 0;
            string externalVictim = Path.Combine(notRoot, "Series", "Victim.cbz");
            string staleVictim = Path.Combine(notRoot, "Series", "StaleVictim.cbz");
            ArchiveDecision staleDecision = new(ArchiveMutationDecision.Proceed, "not-run");
            var logger = new CapturingLogger<LibraryIntegrityChecker>();

            async Task<ExtractedMetadata> ReadMetadataAsync(string path)
            {
                if (
                    string.Equals(
                        NormalizePath(path),
                        NormalizePath(upscaledPath),
                        StringComparison.Ordinal
                    )
                    && Volatile.Read(ref writes) >= 1
                    && Interlocked.Exchange(ref externalMutationRan, 1) == 0
                )
                {
                    await File.WriteAllTextAsync(externalVictim, "external victim", ct);
                    await File.WriteAllTextAsync(staleVictim, "stale victim", ct);
                    OriginalArchiveIndex staleSnapshot = OriginalArchiveIndex.FromSingleChapter(
                        chapter,
                        notRoot
                    );
                    OriginalArchiveIndex externalSnapshot = OriginalArchiveIndex.FromSingleChapter(
                        chapter,
                        notRoot
                    );
                    ArchiveDecision externalDecision =
                        await ArchiveMutationBoundary.DeleteFileAsync(
                            externalVictim,
                            notRoot,
                            logger,
                            externalSnapshot,
                            ownerChapterId: chapter.Id,
                            operationTargetsOwnOriginal: false,
                            cancellationToken: ct
                        );
                    Assert.Equal(ArchiveMutationDecision.Proceed, externalDecision.Action);
                    staleDecision = await ArchiveMutationBoundary.DeleteFileAsync(
                        staleVictim,
                        notRoot,
                        logger,
                        staleSnapshot,
                        ownerChapterId: chapter.Id,
                        operationTargetsOwnOriginal: false,
                        cancellationToken: ct
                    );
                }

                return state.TryGetValue(NormalizePath(path), out ExtractedMetadata? current)
                    ? current
                    : new ExtractedMetadata("Series", "Ch1", "1");
            }

            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(ci => ReadMetadataAsync(ci.Arg<string>()));
            _metadata
                .ReadComicInfoAsync(Arg.Any<string>())
                .Returns(async ci => new ComicInfoReadResult(
                    true,
                    await ReadMetadataAsync(ci.Arg<string>())
                ));
            _metadata
                .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
                .Returns(ci =>
                {
                    string path = ci.ArgAt<string>(0);
                    Interlocked.Increment(ref writes);
                    state[NormalizePath(path)] = ci.ArgAt<ExtractedMetadata>(1);
                    return Task.CompletedTask;
                });
            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            long versionBefore = MutationGateTestSupport.Version([notRoot]);
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(1, Volatile.Read(ref externalMutationRan));
            Assert.Equal(2, Volatile.Read(ref writes));
            Assert.Equal(1, checker.MutationEpochCreateCount);
            Assert.True(checker.MutationEpochOriginalIndexLoadCount >= 2);
            Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
            Assert.Contains(
                "predates a completed library-wide mutation",
                staleDecision.Reason,
                StringComparison.Ordinal
            );
            Assert.True(File.Exists(staleVictim));
            Assert.True(MutationGateTestSupport.Version([notRoot]) > versionBefore);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_FailedMutationBatch_PoisonsEpochAndNextBatchReloads()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = "Ch1.cbz",
                    RelativePath = relative,
                    Manga = manga,
                    IsUpscaled = true,
                }
            );
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
            CreateCbz(
                originalPath,
                ("001.jpg", pngHeader),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            CreateCbz(
                upscaledPath,
                ("001.jpg", pngHeader),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            _cbzConverter
                .FixImageExtensionsInCbz(originalPath)
                .Returns(_ => throw new InvalidDataException("simulated fix failure"));
            _cbzConverter.FixImageExtensionsInCbz(upscaledPath).Returns(true);
            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var options = Options.Create(
                new IntegrityCheckerConfig { MaxParallelism = 1, FixImageExtensions = true }
            );
            long versionBefore = MutationGateTestSupport.Version([notRoot]);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                options: options
            );

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(1, checker.MutationEpochCreateCount);
            Assert.True(checker.MutationEpochOriginalIndexLoadCount >= 2);
            Assert.True(MutationGateTestSupport.Version([notRoot]) > versionBefore);
            _cbzConverter.Received(1).FixImageExtensionsInCbz(originalPath);
            _cbzConverter.Received(1).FixImageExtensionsInCbz(upscaledPath);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_HealthyFixImageExtensionsEnabled_CreatesNoEpochAndDoesNotAdvanceVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
            CreateCbz(
                originalPath,
                ("001.png", pngHeader),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            CreateCbz(
                upscaledPath,
                ("001.png", pngHeader),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = "Ch1.cbz",
                    RelativePath = relative,
                    Manga = manga,
                    IsUpscaled = true,
                }
            );
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var options = Options.Create(
                new IntegrityCheckerConfig { MaxParallelism = 1, FixImageExtensions = true }
            );
            long versionBefore = MutationGateTestSupport.Version([notRoot, upscaledRoot]);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                options: options
            );

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.False(changed);
            Assert.Equal(0, checker.MutationEpochCreateCount);
            Assert.Equal(0L, checker.MutationEpochOriginalIndexLoadCount);
            Assert.Equal(0L, checker.MutationEpochFilenameMapBuildCount);
            Assert.Empty(checker.FilenameMapBuildCountsByRoot);
            Assert.Equal(versionBefore, MutationGateTestSupport.Version([notRoot, upscaledRoot]));
            _cbzConverter.DidNotReceiveWithAnyArgs().FixImageExtensionsInCbz(default!);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_DriftedImageExtensions_FixesAndAdvancesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
            CreateCbz(
                originalPath,
                ("001.jpg", pngHeader),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            CreateCbz(
                upscaledPath,
                ("001.jpg", pngHeader),
                ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
            );
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = "Ch1.cbz",
                    RelativePath = relative,
                    Manga = manga,
                    IsUpscaled = true,
                }
            );
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            _cbzConverter.FixImageExtensionsInCbz(originalPath).Returns(true);
            _cbzConverter.FixImageExtensionsInCbz(upscaledPath).Returns(true);
            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var options = Options.Create(
                new IntegrityCheckerConfig { MaxParallelism = 1, FixImageExtensions = true }
            );
            long versionBefore = MutationGateTestSupport.Version([notRoot, upscaledRoot]);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                options: options
            );

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            _cbzConverter.Received(1).FixImageExtensionsInCbz(originalPath);
            _cbzConverter.Received(1).FixImageExtensionsInCbz(upscaledPath);
            Assert.Equal(1, checker.MutationEpochCreateCount);
            Assert.True(MutationGateTestSupport.Version([notRoot]) > versionBefore);
            Assert.True(MutationGateTestSupport.Version([upscaledRoot]) > versionBefore);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_RefusedMoveAfterTargetDirectoryPrepared_LeavesNoStrayEmptyTargetDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "New Title", Library = library };
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
            string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
            string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
            string oldOriginal = Path.Combine(notRoot, oldRelative);
            string canonicalOriginal = Path.Combine(notRoot, canonicalRelative);
            string targetDirectory = Path.GetDirectoryName(canonicalOriginal)!;
            Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
            await File.WriteAllTextAsync(oldOriginal, "original bytes", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = oldRelative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("New Title", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            long versionBefore = MutationGateTestSupport.Version([notRoot]);
            long upscaledVersionBefore = MutationGateTestSupport.Version([upscaledRoot]);
            int hookCalls = 0;
            bool targetDirectoryExistedAtHook = false;
            long versionAtHook = -1;
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMoveBoundaryValidation = () =>
                {
                    Interlocked.Increment(ref hookCalls);
                    targetDirectoryExistedAtHook = Directory.Exists(targetDirectory);
                    versionAtHook = MutationGateTestSupport.Version([notRoot]);
                    LibraryArchiveMutationGate.MarkLibraryMutated([notRoot]);
                },
            };

            await checker.CheckIntegrity(library, ct);

            Assert.Equal(1, Volatile.Read(ref hookCalls));
            Assert.True(targetDirectoryExistedAtHook);
            Assert.Equal(versionBefore, versionAtHook);
            Assert.Equal(versionBefore + 2, MutationGateTestSupport.Version([notRoot]));
            Assert.True(MutationGateTestSupport.Version([upscaledRoot]) > upscaledVersionBefore);
            Assert.True(File.Exists(oldOriginal));
            Assert.False(File.Exists(canonicalOriginal));
            Assert.False(Directory.Exists(targetDirectory));
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(oldRelative, reloaded.RelativePath);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("truncated")]
    [InlineData("empty")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_CorruptOrTruncatedImageExtensionPreflight_DoesNotSkipAndPreservesArchive(
        string archiveKind
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            switch (archiveKind)
            {
                case "corrupt":
                    await File.WriteAllBytesAsync(
                        originalPath,
                        Encoding.UTF8.GetBytes("this is not a zip archive"),
                        ct
                    );
                    break;
                case "truncated":
                    CreateCbz(
                        originalPath,
                        ("001.jpg", [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46]),
                        ("ComicInfo.xml", Encoding.UTF8.GetBytes(ValidComicInfoXml))
                    );
                    byte[] full = await File.ReadAllBytesAsync(originalPath, ct);
                    await File.WriteAllBytesAsync(originalPath, full[..15], ct);
                    break;
                default:
                    await File.WriteAllBytesAsync(originalPath, [], ct);
                    break;
            }

            byte[] bytesBefore = await File.ReadAllBytesAsync(originalPath, ct);
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = "Ch1.cbz",
                    RelativePath = relative,
                    Manga = manga,
                    IsUpscaled = false,
                }
            );
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            _cbzConverter
                .FixImageExtensionsInCbz(originalPath)
                .Returns(_ => throw new InvalidDataException("simulated fix failure"));
            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var options = Options.Create(
                new IntegrityCheckerConfig { MaxParallelism = 1, FixImageExtensions = true }
            );
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(
                ctx,
                new GenericFileSystem(),
                logger,
                options: options
            );

            await checker.CheckIntegrity(library, ct);

            _cbzConverter.Received(1).FixImageExtensionsInCbz(originalPath);
            Assert.True(checker.MutationEpochCreateCount >= 1);
            Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Failed to fix image extensions in",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains("Continuing with other checks", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_NestedRefusalOnPoisonedEpoch_ReleasesOuterBatchLease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "New Title", Library = library };
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Alt Title", Manga = manga });
            string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
            string locatedRelative = Path.Combine("Alt Title", "Ch1.cbz");
            string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = oldRelative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string locatedOriginal = Path.Combine(notRoot, locatedRelative);
            string canonicalOriginal = Path.Combine(notRoot, canonicalRelative);
            string locatedUpscaled = Path.Combine(upscaledRoot, locatedRelative);
            string oldUpscaled = Path.Combine(upscaledRoot, oldRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(locatedOriginal)!);
            Directory.CreateDirectory(Path.GetDirectoryName(locatedUpscaled)!);
            Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaled)!);
            await File.WriteAllTextAsync(locatedOriginal, "original bytes", ct);
            await File.WriteAllTextAsync(locatedUpscaled, "upscaled alt bytes", ct);
            await File.WriteAllTextAsync(oldUpscaled, "upscaled old bytes", ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("New Title", "Ch1", "1"));
            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var fileSystem = new PoisoningMoveFileSystem(locatedUpscaled);
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, fileSystem, logger);
            LibraryScanCache scanCache = CreateScanCache();
            try
            {
                bool result = await ProcessChapterByIdWithScanCacheAsync(
                    checker,
                    chapter.Id,
                    scanCache,
                    ct
                );
                Assert.True(result);
            }
            finally
            {
                await scanCache.DisposeAsync();
            }

            Assert.Equal(1, fileSystem.PoisonedMoveCount);
            Assert.True(File.Exists(canonicalOriginal));
            Assert.False(File.Exists(locatedOriginal));
            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(notRoot));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(upscaledRoot));
            Assert.Contains(logger.Entries, entry =>
                entry.Message.Contains(
                    "a fresh complete original archive index under the library mutation gate is unavailable",
                    StringComparison.Ordinal
                )
            );

            LibraryArchiveMutationLease lease = await LibraryArchiveMutationGate
                .AcquireAsync([notRoot, upscaledRoot], ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            lease.Dispose();
            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_RefusedMoveWithPreexistingEmptyTargetDirectory_PreservesDirectoryAndDoesNotPublishMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "New Title", Library = library };
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
            string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
            string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
            string oldOriginal = Path.Combine(notRoot, oldRelative);
            string canonicalOriginal = Path.Combine(notRoot, canonicalRelative);
            string targetDirectory = Path.GetDirectoryName(canonicalOriginal)!;
            Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
            Directory.CreateDirectory(targetDirectory);
            await File.WriteAllTextAsync(oldOriginal, "original bytes", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = oldRelative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("New Title", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            long versionBefore = MutationGateTestSupport.Version([notRoot]);
            long upscaledVersionBefore = MutationGateTestSupport.Version([upscaledRoot]);
            long versionAtHook = -1;
            bool targetDirectoryExistedAtHook = false;
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMoveBoundaryValidation = () =>
                {
                    targetDirectoryExistedAtHook = Directory.Exists(targetDirectory);
                    versionAtHook = MutationGateTestSupport.Version([notRoot]);
                    LibraryArchiveMutationGate.MarkLibraryMutated([notRoot]);
                },
            };

            await checker.CheckIntegrity(library, ct);

            Assert.True(targetDirectoryExistedAtHook);
            Assert.Equal(versionBefore, versionAtHook);
            Assert.True(Directory.Exists(targetDirectory));
            Assert.Empty(Directory.EnumerateFileSystemEntries(targetDirectory));
            Assert.True(File.Exists(oldOriginal));
            Assert.False(File.Exists(canonicalOriginal));
            Assert.Equal(versionAtHook + 1, MutationGateTestSupport.Version([notRoot]));
            Assert.Equal(upscaledVersionBefore, MutationGateTestSupport.Version([upscaledRoot]));
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(oldRelative, reloaded.RelativePath);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("exception")]
    [InlineData("cancellation")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MoveTargetDirectoryCreated_ExceptionOrCancellationCleansUpAndPublishesMutation(
        string failureKind
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "New Title", Library = library };
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
            string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
            string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
            string oldOriginal = Path.Combine(notRoot, oldRelative);
            string canonicalOriginal = Path.Combine(notRoot, canonicalRelative);
            string targetDirectory = Path.GetDirectoryName(canonicalOriginal)!;
            Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
            await File.WriteAllTextAsync(oldOriginal, "original bytes", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = oldRelative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("New Title", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            long versionBefore = MutationGateTestSupport.Version([notRoot]);
            long upscaledVersionBefore = MutationGateTestSupport.Version([upscaledRoot]);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool targetDirectoryExistedAtHook = false;
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMoveBoundaryValidation = () =>
                {
                    targetDirectoryExistedAtHook = Directory.Exists(targetDirectory);
                    if (failureKind == "cancellation")
                    {
                        cancellation.Cancel();
                    }
                    else
                    {
                        throw new InvalidOperationException("simulated boundary failure");
                    }
                },
            };

            LibraryScanCache scanCache = CreateScanCache();
            try
            {
                if (failureKind == "cancellation")
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        ProcessChapterByIdWithScanCacheAsync(
                            checker,
                            chapter.Id,
                            scanCache,
                            cancellation.Token
                        )
                    );
                }
                else
                {
                    bool result = await ProcessChapterByIdWithScanCacheAsync(
                        checker,
                        chapter.Id,
                        scanCache,
                        cancellation.Token
                    );
                    Assert.True(result);
                }
            }
            finally
            {
                await scanCache.DisposeAsync();
            }

            if (failureKind == "cancellation")
            {
                Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            }
            else
            {
                Assert.Contains(logger.Entries, entry =>
                    entry.Level == LogLevel.Error
                    && entry.Message.Contains(
                        "An error occurred while checking integrity of chapter",
                        StringComparison.Ordinal
                    )
                );
            }

            Assert.True(targetDirectoryExistedAtHook);
            Assert.False(Directory.Exists(targetDirectory));
            Assert.True(File.Exists(oldOriginal));
            Assert.False(File.Exists(canonicalOriginal));
            Assert.True(MutationGateTestSupport.Version([notRoot]) > versionBefore);
            Assert.True(MutationGateTestSupport.Version([upscaledRoot]) > upscaledVersionBefore);
            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(oldRelative, reloaded.RelativePath);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MoveTargetDirectoryPopulatedAfterCreation_RefusalCleanupPreservesDirectoryAndFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "New Title", Library = library };
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
            string oldRelative = Path.Combine("Old Title", "Ch1.cbz");
            string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
            string oldOriginal = Path.Combine(notRoot, oldRelative);
            string canonicalOriginal = Path.Combine(notRoot, canonicalRelative);
            string targetDirectory = Path.GetDirectoryName(canonicalOriginal)!;
            Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
            await File.WriteAllTextAsync(oldOriginal, "original bytes", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = oldRelative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("New Title", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            long versionBefore = MutationGateTestSupport.Version([notRoot]);
            long upscaledVersionBefore = MutationGateTestSupport.Version([upscaledRoot]);
            string preservedFile = Path.Combine(targetDirectory, "concurrent.cbz");
            byte[] preservedBytes = "concurrent"u8.ToArray();
            int hookCalls = 0;
            bool targetDirectoryExistedAtHook = false;
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeMoveBoundaryValidation = () =>
                {
                    Interlocked.Increment(ref hookCalls);
                    targetDirectoryExistedAtHook = Directory.Exists(targetDirectory);
                    File.WriteAllBytes(preservedFile, preservedBytes);
                    throw new InvalidOperationException(
                        "simulated boundary failure after target directory populated"
                    );
                },
            };

            LibraryScanCache scanCache = CreateScanCache();
            try
            {
                bool result = await ProcessChapterByIdWithScanCacheAsync(
                    checker,
                    chapter.Id,
                    scanCache,
                    ct
                );
                Assert.True(result);
            }
            finally
            {
                await scanCache.DisposeAsync();
            }

            Assert.Equal(1, Volatile.Read(ref hookCalls));
            Assert.True(targetDirectoryExistedAtHook);
            Assert.True(Directory.Exists(targetDirectory));
            Assert.True(File.Exists(preservedFile));
            Assert.Equal(preservedBytes, await File.ReadAllBytesAsync(preservedFile, ct));
            Assert.True(File.Exists(oldOriginal));
            Assert.False(File.Exists(canonicalOriginal));
            Assert.True(MutationGateTestSupport.Version([notRoot]) > versionBefore);
            Assert.True(MutationGateTestSupport.Version([upscaledRoot]) > upscaledVersionBefore);
            Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(oldRelative, reloaded.RelativePath);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("dirty")]
    [InlineData("incomplete")]
    [Trait("Category", "Integration")]
    public async Task CheckEpoch_BuiltRootMapDirtyOrIncompleteAtBatchCompletion_PoisonsAndNextBatchReloadsFresh(
        string mapState
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string originalRelative = Path.Combine("Series", "RowA.cbz");
            var chapter = new Chapter
            {
                FileName = "RowA.cbz",
                RelativePath = originalRelative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            var counters = new IntegrityCounters();
            await using var scanCache = new LibraryScanCache(counters);
            long versionBefore = MutationGateTestSupport.Version([notRoot, upscaledRoot]);

            LibraryMutationBatch firstBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            OriginalArchiveIndex? firstIndex;
            LibraryScanCache.LibraryMutationCommitEpoch? epoch;
            try
            {
                (firstIndex, epoch) = await scanCache.AcquireEpochUnderHeldBatchAsync(
                    ctx,
                    library,
                    counters,
                    ct
                );
                Assert.NotNull(firstIndex);
                Assert.NotNull(epoch);
                Assert.True(epoch!.EnsureRootFilenameSnapshot(notRoot, null).Complete);
                if (mapState == "dirty")
                {
                    epoch.InvalidateAllFilenameMaps();
                }
                else
                {
                    string missingRoot = Path.Combine(temp, "missing-root");
                    RootFilenameCandidateSnapshot incomplete = epoch.EnsureRootFilenameSnapshot(
                        missingRoot,
                        null
                    );
                    Assert.False(incomplete.Complete);
                }

                firstBatch.MarkMutationStarting();
                Assert.False(epoch.PublishBatchMutationVersionAndRefreshBaseline(firstBatch));
                Assert.True(epoch.IsPoisoned);
                Assert.Null(epoch.CurrentIndex);
                Assert.True(firstIndex!.IsStale);
                Assert.False(firstBatch.MutationVersionPublished);
            }
            finally
            {
                await firstBatch.DisposeAsync();
            }

            Assert.True(firstBatch.MutationVersionPublished);
            Assert.True(MutationGateTestSupport.Version([notRoot]) > versionBefore);

            Chapter tracked = await ctx.Chapters.FirstAsync(c => c.Id == chapter.Id, ct);
            tracked.RelativePath = Path.Combine("Series", "RowB.cbz");
            tracked.FileName = "RowB.cbz";
            await ctx.SaveChangesAsync(ct);
            string otherDirectory = Path.Combine(notRoot, "Other");
            Directory.CreateDirectory(otherDirectory);
            string candidateRowA = Path.Combine(otherDirectory, "RowA.cbz");
            string candidateRowB = Path.Combine(otherDirectory, "RowB.cbz");
            await File.WriteAllTextAsync(candidateRowA, "candidate a", ct);
            await File.WriteAllTextAsync(candidateRowB, "candidate b", ct);

            long loadsBefore = counters.ReadEpochIndexLoad();
            long mapBuildsBefore = counters.ReadEpochFilenameMapBuild();
            LibraryMutationBatch secondBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            try
            {
                (
                    OriginalArchiveIndex? secondIndex,
                    LibraryScanCache.LibraryMutationCommitEpoch? secondEpoch
                ) = await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
                Assert.NotNull(secondIndex);
                Assert.NotNull(secondEpoch);
                Assert.Same(epoch, secondEpoch);
                Assert.NotSame(firstIndex, secondIndex);
                Assert.False(secondEpoch!.IsPoisoned);
                Assert.Equal(loadsBefore + 1, counters.ReadEpochIndexLoad());
                Assert.Null(
                    secondEpoch.FindMovedOriginalConflict(candidateRowA, secondIndex!, chapter.Id)
                );
                Assert.NotNull(
                    secondEpoch.FindMovedOriginalConflict(candidateRowB, secondIndex!, chapter.Id)
                );
                Assert.True(secondEpoch.EnsureRootFilenameSnapshot(notRoot, null).Complete);
                Assert.True(counters.ReadEpochFilenameMapBuild() > mapBuildsBefore);
            }
            finally
            {
                await secondBatch.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckEpoch_TryAddChapterPaths_KeepsTrackedRowPathAndIndexesNewChapterFileName()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Series", "Ch1.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            var counters = new IntegrityCounters();
            await using var scanCache = new LibraryScanCache(counters);
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            try
            {
                (OriginalArchiveIndex? index, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                    await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
                Assert.NotNull(index);
                Assert.NotNull(epoch);
                string extraRelative = Path.Combine("Extra", "Ch2.cbz");
                Assert.True(
                    epoch!.TryAddChapterPaths(chapter.Id, [Path.Combine(notRoot, extraRelative)])
                );
                string otherDirectory = Path.Combine(notRoot, "Other");
                Directory.CreateDirectory(otherDirectory);
                string firstCandidate = Path.Combine(otherDirectory, "Ch1.cbz");
                await File.WriteAllTextAsync(firstCandidate, "candidate one", ct);
                OriginalArchiveIndex currentIndex = epoch.CurrentIndex!;
                Assert.NotNull(
                    epoch.FindMovedOriginalConflict(firstCandidate, currentIndex, chapter.Id)
                );

                const int newChapterId = 9999;
                string newRelative = Path.Combine("New", "Ch9.cbz");
                Assert.True(
                    epoch.TryAddChapterPaths(newChapterId, [Path.Combine(notRoot, newRelative)])
                );
                string newCandidate = Path.Combine(otherDirectory, "Ch9.cbz");
                await File.WriteAllTextAsync(newCandidate, "candidate nine", ct);
                Assert.NotNull(
                    epoch.FindMovedOriginalConflict(
                        newCandidate,
                        epoch.CurrentIndex!,
                        ownerChapterId: newChapterId
                    )
                );
            }
            finally
            {
                await batch.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckEpoch_TryRemoveChapterPathIfIndexed_VersionStaleSnapshotPoisonsAndReturnsFalse()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            var counters = new IntegrityCounters();
            await using var scanCache = new LibraryScanCache(counters);
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            try
            {
                (OriginalArchiveIndex? index, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                    await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
                Assert.NotNull(index);
                Assert.NotNull(epoch);
                string originalPath = Path.Combine(notRoot, relative);
                Assert.True(index!.HasChapterPath(chapter.Id, originalPath));

                // A usable snapshot keeps the absent-path shortcut.
                Assert.True(
                    epoch!.TryRemoveChapterPathIfIndexed(
                        chapter.Id,
                        Path.Combine(notRoot, "Series", "Missing.cbz")
                    )
                );
                Assert.False(epoch.IsPoisoned);
                Assert.NotNull(epoch.CurrentIndex);

                long versionBefore = MutationGateTestSupport.Version([notRoot]);
                LibraryArchiveMutationGate.MarkLibraryMutated([notRoot]);
                Assert.True(MutationGateTestSupport.Version([notRoot]) > versionBefore);

                // The path is still indexed but the snapshot now predates a completed mutation:
                // HasChapterPath answers false for it, so the absence shortcut must not run.
                Assert.False(epoch.TryRemoveChapterPathIfIndexed(chapter.Id, originalPath));
                Assert.True(epoch.IsPoisoned);
                Assert.Null(epoch.CurrentIndex);
                Assert.True(index.IsStale);
            }
            finally
            {
                await batch.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_ManyMissingSameFileNameChapters_MovedOriginalEvaluationsPositiveAndBounded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const int missingCount = 4;
            const int unrelatedCount = 24;
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };

            // Every missing row shares the same file name. The first one (lowest chapter id) is
            // processed first by the batch commit and still has the other same-named missing rows
            // in the filename index bucket when its upscaled archive removal checks moved-original
            // conflicts. The others are in unrelated series directories so the bounded loop visits
            // each one and finds no conflict.
            for (int i = 0; i < missingCount; i++)
            {
                string title = i == 0 ? "MissingSharedSeries" : $"MissingSeries{i}";
                var manga = new Manga { PrimaryTitle = title, Library = library };
                string relative = Path.Combine(title, "Ch1.cbz");
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = "Ch1.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = i == 0,
                    }
                );
                library.MangaSeries.Add(manga);
                if (i == 0)
                {
                    string upscaledPath = Path.Combine(upscaledRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                    await File.WriteAllTextAsync(upscaledPath, "missing upscaled", ct);
                }
            }

            var fillerManga = new Manga { PrimaryTitle = "FillerSeries", Library = library };
            string fillerDirectory = Path.Combine(notRoot, "FillerSeries");
            Directory.CreateDirectory(fillerDirectory);
            for (int i = 0; i < unrelatedCount; i++)
            {
                string fileName = $"Other{i}.cbz";
                string relative = Path.Combine("FillerSeries", fileName);
                fillerManga.Chapters.Add(
                    new Chapter
                    {
                        FileName = fileName,
                        RelativePath = relative,
                        Manga = fillerManga,
                        IsUpscaled = false,
                    }
                );
                await File.WriteAllTextAsync(
                    Path.Combine(notRoot, relative),
                    $"unrelated original {i}",
                    ct
                );
            }

            library.MangaSeries.Add(fillerManga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(path =>
            {
                string normalized = NormalizePath(path);
                string directoryName = Path.GetFileName(Path.GetDirectoryName(normalized))
                    ?? "Series";
                return new ExtractedMetadata(directoryName, "Ch1", "1");
            });
            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(
                unrelatedCount,
                await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
            );
            Assert.Empty(Directory.EnumerateFiles(upscaledRoot, "*", SearchOption.AllDirectories));
            long evaluations = checker.MovedOriginalConflictRowEvaluationCount;
            Assert.Equal(missingCount - 1, evaluations);
            Assert.True(evaluations < unrelatedCount);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_MultiSameFileNameRows_MovedOriginalConflictThroughFilenameIndexRefusesAndPreserves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const int healthySameNameCount = 4;
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };

            for (int i = 0; i < healthySameNameCount; i++)
            {
                string title = $"OtherSeries{i}";
                var otherManga = new Manga { PrimaryTitle = title, Library = library };
                string otherRelative = Path.Combine(title, "Ch1.cbz");
                otherManga.Chapters.Add(
                    new Chapter
                    {
                        FileName = "Ch1.cbz",
                        RelativePath = otherRelative,
                        Manga = otherManga,
                        IsUpscaled = false,
                    }
                );
                library.MangaSeries.Add(otherManga);
                string otherOriginal = Path.Combine(notRoot, otherRelative);
                Directory.CreateDirectory(Path.GetDirectoryName(otherOriginal)!);
                await File.WriteAllTextAsync(otherOriginal, $"other original {i}", ct);
            }

            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            string relative = Path.Combine("Series", "Ch1.cbz");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = relative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notRoot, relative);
            string upscaledPath = Path.Combine(upscaledRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllTextAsync(originalPath, "original bytes", ct);
            await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(false));
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(ci =>
                {
                    string normalized = NormalizePath(ci.Arg<string>());
                    string series = Path.GetFileName(Path.GetDirectoryName(normalized)) ?? "Series";
                    return Task.FromResult(new ExtractedMetadata(series, "Ch1", "1"));
                });
            int analyzeCalls = 0;
            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(_ =>
                {
                    if (Interlocked.Increment(ref analyzeCalls) == 1)
                    {
                        File.Move(originalPath, upscaledPath, overwrite: true);
                    }

                    return new PageDifferenceResult(["001.png"], []);
                });

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            await checker.CheckIntegrity(chapter, ct);

            Assert.Equal(2, analyzeCalls);
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal("original bytes", await File.ReadAllTextAsync(upscaledPath, ct));
            Assert.False(File.Exists(originalPath));
            Assert.InRange(
                checker.MovedOriginalConflictRowEvaluationCount,
                1L,
                healthySameNameCount + 1L
            );
            Chapter reloaded = await ctx
                .Chapters.AsNoTracking()
                .FirstAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(relative, reloaded.RelativePath);
            Assert.True(reloaded.IsUpscaled);
            Assert.Equal(healthySameNameCount + 1, await ctx.Chapters.CountAsync(ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Preserving archive during invalid upscaled archive removal",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(
                    "moved original archive expected at",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("upscaled-policy-refusal")]
    [InlineData("upscaled-root-lost")]
    [InlineData("null-upscaled-root-lost")]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_MultiMissingPolicyOrRootFailureAfterFilenameMapValidation_PreservesAllRowsAndUpscaled(
        string failureMode
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            string movedUpscaledRoot = Path.Combine(temp, "up-moved");
            Directory.CreateDirectory(notRoot);
            bool hasUpscaledRoot = failureMode != "null-upscaled-root-lost";
            if (hasUpscaledRoot)
            {
                Directory.CreateDirectory(upscaledRoot);
            }

            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = hasUpscaledRoot ? upscaledRoot : null,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapters = new List<Chapter>();
            for (int i = 1; i <= 2; i++)
            {
                string relative = Path.Combine("Series", $"Ch{i}.cbz");
                var chapter = new Chapter
                {
                    FileName = $"Ch{i}.cbz",
                    RelativePath = relative,
                    Manga = manga,
                    IsUpscaled = hasUpscaledRoot,
                };
                chapters.Add(chapter);
                manga.Chapters.Add(chapter);
                if (hasUpscaledRoot)
                {
                    string upscaledPath = Path.Combine(upscaledRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                    await File.WriteAllTextAsync(upscaledPath, $"upscaled {i}", ct);
                }
            }

            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            StubStatefulMetadata(_ => new ExtractedMetadata("Series", "Ch1", "1"));
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            if (hasUpscaledRoot)
            {
                _chapterRecognition
                    .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                    .Returns(AsyncEnumerable.Empty<FoundChapter>());
            }

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                AfterMissingCommitFilenameMapValidation = () =>
                {
                    switch (failureMode)
                    {
                        case "upscaled-policy-refusal":
                            library.UpscaledLibraryPath = library.NotUpscaledLibraryPath;
                            break;
                        case "upscaled-root-lost":
                            Directory.Move(upscaledRoot, movedUpscaledRoot);
                            break;
                        default:
                            Directory.Delete(notRoot, recursive: true);
                            break;
                    }
                },
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(
                2,
                await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
            );
            foreach (Chapter chapter in chapters)
            {
                Chapter reloaded = await ctx
                    .Chapters.AsNoTracking()
                    .FirstAsync(c => c.Id == chapter.Id, ct);
                Assert.Equal(chapter.RelativePath, reloaded.RelativePath);
                Assert.Equal(hasUpscaledRoot, reloaded.IsUpscaled);
            }

            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains("is missing. Removing.", StringComparison.Ordinal)
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "Refusing to commit missing chapter removals for library Lib",
                    StringComparison.Ordinal
                )
            );
            switch (failureMode)
            {
                case "upscaled-policy-refusal":
                    Assert.Contains(logger.Entries, entry =>
                        entry.Level == LogLevel.Warning
                        && entry.Message.Contains(
                            "Refusing missing chapter removal for library Lib:",
                            StringComparison.Ordinal
                        )
                        && entry.Message.Contains(notRoot, StringComparison.Ordinal)
                        && entry.Message.Contains("same path or aliased", StringComparison.Ordinal)
                    );
                    for (int i = 1; i <= 2; i++)
                    {
                        string upscaledPath = Path.Combine(upscaledRoot, "Series", $"Ch{i}.cbz");
                        Assert.True(File.Exists(upscaledPath));
                        Assert.Equal(
                            $"upscaled {i}",
                            await File.ReadAllTextAsync(upscaledPath, ct)
                        );
                    }

                    break;
                case "upscaled-root-lost":
                    Assert.Contains(logger.Entries, entry =>
                        entry.Level == LogLevel.Warning
                        && entry.Message.Contains(
                            "Refusing missing chapter removal for library Lib:",
                            StringComparison.Ordinal
                        )
                        && entry.Message.Contains(upscaledRoot, StringComparison.Ordinal)
                        && entry.Message.Contains("unavailable", StringComparison.Ordinal)
                    );
                    for (int i = 1; i <= 2; i++)
                    {
                        string movedPath = Path.Combine(movedUpscaledRoot, "Series", $"Ch{i}.cbz");
                        Assert.True(File.Exists(movedPath));
                        Assert.Equal($"upscaled {i}", await File.ReadAllTextAsync(movedPath, ct));
                    }

                    break;
                default:
                    Assert.Contains(logger.Entries, entry =>
                        entry.Level == LogLevel.Warning
                        && entry.Message.Contains(
                            "Refusing missing chapter removal for library Lib:",
                            StringComparison.Ordinal
                        )
                        && entry.Message.Contains(notRoot, StringComparison.Ordinal)
                        && entry.Message.Contains(
                            "missing or inaccessible",
                            StringComparison.Ordinal
                        )
                    );
                    break;
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_GuardedDuplicateDeleteCleanup_RunsWhileGateHeldAndBeforeVersionRelease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "New Title", Library = library };
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = "Old Title", Manga = manga });
            string canonicalRelative = Path.Combine("New Title", "Ch1.cbz");
            string originalPath = Path.Combine(notRoot, canonicalRelative);
            string canonicalUpscaled = Path.Combine(upscaledRoot, canonicalRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(canonicalUpscaled)!);
            await File.WriteAllTextAsync(originalPath, "orig", ct);
            await File.WriteAllTextAsync(canonicalUpscaled, "canonical up", ct);
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = canonicalRelative,
                Manga = manga,
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string oldDirectory = Path.Combine(upscaledRoot, "Old Title");
            string stalePath = Path.Combine(oldDirectory, "Ch1.cbz");
            Directory.CreateDirectory(oldDirectory);
            await File.WriteAllTextAsync(stalePath, "canonical up", ct);

            var foundUpscaled = new FoundChapter(
                "Ch1.cbz",
                Path.Combine("Old Title", "Ch1.cbz"),
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Old Title", "Chapter 1", "1")
            );
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(AsyncEnumerable.Empty<FoundChapter>());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(new[] { foundUpscaled }.ToAsyncEnumerable());
            StubPagesEqualOnlyFor(
                originalPath,
                canonicalUpscaled,
                resultForExpectedPair: true,
                resultForOtherPairs: false
            );
            _metadata
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("New Title", "Chapter 1", "1")));

            long versionBefore = MutationGateTestSupport.Version([upscaledRoot]);
            long versionAtCleanup = -1;
            bool gateTrackedAtCleanup = false;
            bool waiterCompletedDuringCleanup = true;
            Task? waiterTask = null;
            int waiterAcquired = 0;
            long waiterSawVersion = -1;
            bool waiterSawOldDirectory = true;
            int hookCalls = 0;
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);
            checker.TestHooks = new LibraryIntegrityCheckerTestHooks
            {
                BeforeGuardedEmptyDirectoryCleanup = sourcePath =>
                {
                    Interlocked.Increment(ref hookCalls);
                    Assert.Equal(stalePath, sourcePath);
                    gateTrackedAtCleanup = LibraryArchiveMutationGate.IsTracked(upscaledRoot);
                    versionAtCleanup = MutationGateTestSupport.Version([upscaledRoot]);
                    async Task ObserveGateReleaseAsync()
                    {
                        using LibraryArchiveMutationLease lease =
                            await LibraryArchiveMutationGate.AcquireAsync(
                                [upscaledRoot],
                                CancellationToken.None
                            );
                        Interlocked.Exchange(ref waiterAcquired, 1);
                        waiterSawVersion = MutationGateTestSupport.Version([upscaledRoot]);
                        waiterSawOldDirectory = Directory.Exists(oldDirectory);
                    }

                    waiterTask = ObserveGateReleaseAsync();
                    waiterCompletedDuringCleanup = waiterTask.IsCompleted;
                    Assert.True(LibraryArchiveMutationGate.ReferencesFor(upscaledRoot) >= 2);
                },
            };

            bool changed = await checker.CheckIntegrity(library, ct);

            Assert.True(changed);
            Assert.Equal(1, Volatile.Read(ref hookCalls));
            Assert.True(gateTrackedAtCleanup);
            Assert.Equal(versionBefore, versionAtCleanup);
            Assert.False(waiterCompletedDuringCleanup);
            Assert.False(Directory.Exists(oldDirectory));
            Assert.True(MutationGateTestSupport.Version([upscaledRoot]) > versionBefore);
            Assert.NotNull(waiterTask);
            await waiterTask!.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, Volatile.Read(ref waiterAcquired));
            Assert.True(waiterSawVersion > versionBefore);
            Assert.False(waiterSawOldDirectory);
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckForOrphanedFiles_WhenGroupProcessingCanceled_PropagatesWithoutPerGroupErrorLogs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var foundOriginals = new List<FoundChapter>();
            var foundUpscaled = new List<FoundChapter>();
            for (int i = 1; i <= 2; i++)
            {
                string relative = Path.Combine("Series", $"Ch{i}.cbz");
                manga.Chapters.Add(
                    new Chapter
                    {
                        FileName = $"Ch{i}.cbz",
                        RelativePath = relative,
                        Manga = manga,
                        IsUpscaled = true,
                        UpscalerProfile = null,
                    }
                );
                var found = new FoundChapter(
                    $"Ch{i}.cbz",
                    relative,
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Series", $"Ch{i}", i.ToString())
                );
                foundOriginals.Add(found);
                foundUpscaled.Add(found);
            }

            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(foundOriginals.ToAsyncEnumerable());
            _chapterRecognition
                .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                .Returns(foundUpscaled.ToAsyncEnumerable());
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _upscalerJsonHandling
                .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    string path = ci.ArgAt<string>(0);
                    if (!path.StartsWith(upscaledRoot, StringComparison.Ordinal))
                    {
                        return Task.FromResult<UpscalerProfileJsonDto?>(null);
                    }

                    cancellation.Cancel();
                    return Task.FromException<UpscalerProfileJsonDto?>(
                        new OperationCanceledException(cancellation.Token)
                    );
                });
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InvokeCheckForOrphanedFilesAsync(
                    checker,
                    library,
                    CreateScanCache(),
                    cancellation.Token
                )
            );

            await _upscalerJsonHandling
                .Received(1)
                .ReadUpscalerJsonAsync(
                    Arg.Is<string>(path => path.StartsWith(upscaledRoot, StringComparison.Ordinal)),
                    Arg.Any<CancellationToken>()
                );
            await _upscalerJsonHandling
                .DidNotReceive()
                .ReadUpscalerJsonAsync(
                    Arg.Is<string>(path => path.StartsWith(notRoot, StringComparison.Ordinal)),
                    Arg.Any<CancellationToken>()
                );
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Message.Contains(
                    "Failed to process orphaned chapter group",
                    StringComparison.Ordinal
                )
            );
            Assert.Equal(
                2,
                await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckForOrphanedFiles_WhenRecognitionCancellationRequested_PropagatesWithoutPathErrorLog()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            Directory.CreateDirectory(notRoot);
            var library = new Library { Name = "Lib", NotUpscaledLibraryPath = notRoot };
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _chapterRecognition
                .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                .Returns(CancelRecognitionAndThrowAsync(cancellation));
            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InvokeCheckForOrphanedFilesAsync(
                    checker,
                    library,
                    CreateScanCache(),
                    cancellation.Token
                )
            );

            Assert.DoesNotContain(logger.Entries, entry =>
                entry.Level == LogLevel.Error
                && entry.Message.Contains(
                    "Error checking for orphaned files in path",
                    StringComparison.Ordinal
                )
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static async IAsyncEnumerable<FoundChapter> CancelRecognitionAndThrowAsync(
        CancellationTokenSource cancellation
    )
    {
        cancellation.Cancel();
        await Task.Yield();
        if (cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellation.Token);
        }

        yield break;
    }

    private sealed class PoisoningMoveFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();
        private readonly string _poisonSourcePath;
        private int _poisonedMoveCount;

        public PoisoningMoveFileSystem(string poisonSourcePath)
        {
            _poisonSourcePath = poisonSourcePath;
        }

        public int PoisonedMoveCount => Volatile.Read(ref _poisonedMoveCount);

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            if (
                string.Equals(
                    Path.GetFullPath(sourceFileName),
                    Path.GetFullPath(_poisonSourcePath),
                    StringComparison.Ordinal
                )
            )
            {
                Interlocked.Increment(ref _poisonedMoveCount);
                File.Delete(sourceFileName);
                throw new IOException("simulated ambiguous upscaled archive move failure");
            }

            _inner.Move(sourceFileName, destFileName, overwrite);
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _entriesLock = new();
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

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
            string message = formatter(state, exception);
            lock (_entriesLock)
            {
                Entries.Add((logLevel, message, exception));
            }
        }
    }

    private sealed class TestDbContextFactory : IDbContextFactory<ApplicationDbContext>
    {
        private readonly SharedSqliteDb _db;

        public TestDbContextFactory(SharedSqliteDb db)
        {
            _db = db;
        }

        public ApplicationDbContext CreateDbContext()
        {
            return _db.CreateContext();
        }

        public Task<ApplicationDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default
        )
        {
            return Task.FromResult(_db.CreateContext());
        }
    }

    private sealed class OptionsDbContextFactory(DbContextOptions<ApplicationDbContext> options)
        : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);

        public Task<ApplicationDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult(new ApplicationDbContext(options));
    }

    private static bool IsFullChapterSnapshotSelectCommand(string command) =>
        command.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
        && command.Contains("UpscalerProfileId", StringComparison.OrdinalIgnoreCase)
        && command.Contains("\"LibraryId\" = @", StringComparison.Ordinal)
        && !command.Contains("\"RelativePath\" = @", StringComparison.Ordinal)
        && !command.Contains("\"FileName\" = @", StringComparison.Ordinal)
        && !command.Contains("\"MangaId\" = @", StringComparison.Ordinal)
        && !command.Contains("\"Id\" = @", StringComparison.Ordinal);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckForOrphanedFiles_DriftedOldTitleGroups_SnapshotDeltaScalesWithGroupCount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new CountingCommandInterceptor();
        DbContextOptions<ApplicationDbContext> options = _db.CreateOptions(builder =>
            builder.AddInterceptors(interceptor)
        );
        var factory = new OptionsDbContextFactory(options);
        await using (ApplicationDbContext schema = factory.CreateDbContext())
        {
            await schema.Database.EnsureCreatedAsync(ct);
        }

        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

        const int fillerCount = 6;

        async Task<(
            int FullReloads,
            long RowsLoaded,
            long TargetedRefreshes,
            int FullSnapshotSelects
        )> RunDriftedAsync(int driftedCount)
        {
            string temp = Directory.CreateTempSubdirectory().FullName;
            try
            {
                string notRoot = Path.Combine(temp, "orig");
                string upscaledRoot = Path.Combine(temp, "up");
                Directory.CreateDirectory(notRoot);
                Directory.CreateDirectory(upscaledRoot);
                var library = new Library
                {
                    Name = $"DriftLib{driftedCount}",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                };
                string seriesTitle = $"New Title{driftedCount}";
                string oldTitle = $"Old Title{driftedCount}";
                var manga = new Manga { PrimaryTitle = seriesTitle, Library = library };
                manga.OtherTitles.Add(
                    new MangaAlternativeTitle { Title = oldTitle, Manga = manga }
                );
                var fillerManga = new Manga
                {
                    PrimaryTitle = $"Filler{driftedCount}",
                    Library = library,
                };
                for (int i = 1; i <= fillerCount; i++)
                {
                    fillerManga.Chapters.Add(
                        new Chapter
                        {
                            FileName = $"Filler{i}.cbz",
                            RelativePath = Path.Combine(fillerManga.PrimaryTitle, $"Filler{i}.cbz"),
                            Manga = fillerManga,
                            IsUpscaled = false,
                        }
                    );
                }

                var foundOriginals = new List<FoundChapter>();
                for (int i = 1; i <= driftedCount; i++)
                {
                    string fileName = $"Ch{i}.cbz";
                    string oldRelative = Path.Combine(oldTitle, fileName);
                    string oldPath = Path.Combine(notRoot, oldRelative);
                    Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
                    await File.WriteAllTextAsync(oldPath, $"orig {i}", ct);
                    manga.Chapters.Add(
                        new Chapter
                        {
                            FileName = fileName,
                            RelativePath = oldRelative,
                            Manga = manga,
                            IsUpscaled = false,
                        }
                    );
                    foundOriginals.Add(
                        new FoundChapter(
                            fileName,
                            oldRelative,
                            ChapterStorageType.Cbz,
                            new ExtractedMetadata(seriesTitle, "Ch1", "1")
                        )
                    );
                }

                library.MangaSeries.Add(manga);
                library.MangaSeries.Add(fillerManga);
                await using (ApplicationDbContext seed = factory.CreateDbContext())
                {
                    seed.Libraries.Add(library);
                    await seed.SaveChangesAsync(ct);
                }

                _chapterRecognition
                    .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                    .Returns(foundOriginals.ToAsyncEnumerable());
                _chapterRecognition
                    .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                    .Returns(Array.Empty<FoundChapter>().ToAsyncEnumerable());
                StubStatefulMetadata(_ => new ExtractedMetadata(seriesTitle, "Ch1", "1"));

                var logger = new CapturingLogger<LibraryIntegrityChecker>();
                await using ApplicationDbContext ctx = factory.CreateDbContext();
                LibraryIntegrityChecker checker = CreateChecker(
                    ctx,
                    new GenericFileSystem(),
                    logger,
                    factory: factory
                );
                LibraryScanCache scanCache = CreateScanCache();
                interceptor.Reset();
                bool changed = await InvokeCheckForOrphanedFilesAsync(
                    checker,
                    library,
                    scanCache,
                    ct
                );

                Assert.True(changed);
                Assert.Equal(
                    driftedCount + fillerCount,
                    await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
                );
                List<Chapter> driftedRows = await ctx
                    .Chapters.AsNoTracking()
                    .Where(c => c.MangaId == manga.Id)
                    .OrderBy(c => c.FileName)
                    .ToListAsync(ct);
                Assert.Equal(driftedCount, driftedRows.Count);
                for (int i = 1; i <= driftedCount; i++)
                {
                    string fileName = $"Ch{i}.cbz";
                    string canonicalRelative = Path.Combine(seriesTitle, fileName);
                    Chapter row = driftedRows.First(c => c.FileName == fileName);
                    Assert.Equal(canonicalRelative, row.RelativePath);
                    Assert.False(File.Exists(Path.Combine(notRoot, oldTitle, fileName)));
                    Assert.Equal(
                        $"orig {i}",
                        await File.ReadAllTextAsync(Path.Combine(notRoot, canonicalRelative), ct)
                    );
                }

                Assert.Equal(
                    fillerCount,
                    await ctx.Chapters.CountAsync(c => c.MangaId == fillerManga.Id, ct)
                );
                Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);

                IReadOnlyList<string> commands = interceptor.Commands;
                return (
                    (int)checker.OrphanSnapshotFullReloadCount,
                    checker.OrphanSnapshotRowsLoadedCount,
                    checker.OrphanSnapshotTargetedRefreshCount,
                    commands.Count(IsFullChapterSnapshotSelectCommand)
                );
            }
            finally
            {
                Directory.Delete(temp, recursive: true);
            }
        }

        (int FullReloads, long RowsLoaded, long TargetedRefreshes, int FullSnapshotSelects) small =
            await RunDriftedAsync(2);
        (int FullReloads, long RowsLoaded, long TargetedRefreshes, int FullSnapshotSelects) large =
            await RunDriftedAsync(8);

        const int smallN = 2 + fillerCount;
        const int largeN = 8 + fillerCount;
        Assert.Equal(1, small.FullReloads);
        Assert.Equal(1, large.FullReloads);
        Assert.Equal(1, small.FullSnapshotSelects);
        Assert.Equal(1, large.FullSnapshotSelects);
        Assert.InRange(small.RowsLoaded, smallN, smallN + 2L * 2 + 2);
        Assert.InRange(large.RowsLoaded, largeN, largeN + 2L * 8 + 2);
        Assert.InRange(small.TargetedRefreshes, 2L * 2, 4L * 2);
        Assert.InRange(large.TargetedRefreshes, 2L * 8, 4L * 8);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckForOrphanedFiles_RefusedOrphanCreations_SnapshotDeltaScalesWithGroupCount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new CountingCommandInterceptor();
        DbContextOptions<ApplicationDbContext> options = _db.CreateOptions(builder =>
            builder.AddInterceptors(interceptor)
        );
        var factory = new OptionsDbContextFactory(options);
        await using (ApplicationDbContext schema = factory.CreateDbContext())
        {
            await schema.Database.EnsureCreatedAsync(ct);
        }

        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));

        const int fillerCount = 6;

        async Task<(
            int FullReloads,
            long RowsLoaded,
            long TargetedRefreshes,
            int FullSnapshotSelects
        )> RunRefusedAsync(int refusedCount)
        {
            string temp = Directory.CreateTempSubdirectory().FullName;
            try
            {
                string notRoot = Path.Combine(temp, "orig");
                string upscaledRoot = Path.Combine(temp, "up");
                Directory.CreateDirectory(notRoot);
                Directory.CreateDirectory(upscaledRoot);
                string seriesTitle = $"Series{refusedCount}";
                string oldDirName = $"Old{refusedCount}";
                Directory.CreateDirectory(Path.Combine(notRoot, seriesTitle));
                var library = new Library
                {
                    Name = $"RefuseLib{refusedCount}",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                };
                var manga = new Manga { PrimaryTitle = seriesTitle, Library = library };
                var fillerManga = new Manga
                {
                    PrimaryTitle = $"Filler{refusedCount}",
                    Library = library,
                };
                for (int i = 1; i <= fillerCount; i++)
                {
                    fillerManga.Chapters.Add(
                        new Chapter
                        {
                            FileName = $"Filler{i}.cbz",
                            RelativePath = Path.Combine(fillerManga.PrimaryTitle, $"Filler{i}.cbz"),
                            Manga = fillerManga,
                            IsUpscaled = false,
                        }
                    );
                }

                var foundOriginals = new List<FoundChapter>();
                for (int i = 1; i <= refusedCount; i++)
                {
                    string fileName = $"Ch{i}.cbz";
                    string oldRelative = Path.Combine(oldDirName, fileName);
                    string sourcePath = Path.Combine(notRoot, oldRelative);
                    Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
                    await File.WriteAllTextAsync(sourcePath, $"orphan source {i}", ct);
                    string canonicalRelative = Path.Combine(seriesTitle, fileName);
                    string targetPath = Path.Combine(notRoot, canonicalRelative);
                    await File.WriteAllTextAsync(targetPath, $"existing canonical {i}", ct);
                    foundOriginals.Add(
                        new FoundChapter(
                            fileName,
                            oldRelative,
                            ChapterStorageType.Cbz,
                            new ExtractedMetadata(seriesTitle, "Ch1", "1")
                        )
                    );
                }

                library.MangaSeries.Add(manga);
                library.MangaSeries.Add(fillerManga);
                await using (ApplicationDbContext seed = factory.CreateDbContext())
                {
                    seed.Libraries.Add(library);
                    await seed.SaveChangesAsync(ct);
                }

                _chapterRecognition
                    .FindAllChaptersAt(notRoot, null, Arg.Any<CancellationToken>())
                    .Returns(foundOriginals.ToAsyncEnumerable());
                _chapterRecognition
                    .FindAllChaptersAt(upscaledRoot, null, Arg.Any<CancellationToken>())
                    .Returns(Array.Empty<FoundChapter>().ToAsyncEnumerable());
                StubStatefulMetadata(_ => new ExtractedMetadata(seriesTitle, "Ch1", "1"));

                var logger = new CapturingLogger<LibraryIntegrityChecker>();
                await using ApplicationDbContext ctx = factory.CreateDbContext();
                LibraryIntegrityChecker checker = CreateChecker(
                    ctx,
                    new GenericFileSystem(),
                    logger,
                    factory: factory
                );
                LibraryScanCache scanCache = CreateScanCache();
                interceptor.Reset();
                bool changed = await InvokeCheckForOrphanedFilesAsync(
                    checker,
                    library,
                    scanCache,
                    ct
                );

                Assert.False(changed);
                Assert.Equal(
                    fillerCount,
                    await ctx.Chapters.CountAsync(c => c.Manga.LibraryId == library.Id, ct)
                );
                for (int i = 1; i <= refusedCount; i++)
                {
                    string fileName = $"Ch{i}.cbz";
                    Assert.Equal(
                        $"orphan source {i}",
                        await File.ReadAllTextAsync(Path.Combine(notRoot, oldDirName, fileName), ct)
                    );
                    Assert.Equal(
                        $"existing canonical {i}",
                        await File.ReadAllTextAsync(
                            Path.Combine(notRoot, seriesTitle, fileName),
                            ct
                        )
                    );
                }

                Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
                IReadOnlyList<string> commands = interceptor.Commands;
                return (
                    (int)checker.OrphanSnapshotFullReloadCount,
                    checker.OrphanSnapshotRowsLoadedCount,
                    checker.OrphanSnapshotTargetedRefreshCount,
                    commands.Count(IsFullChapterSnapshotSelectCommand)
                );
            }
            finally
            {
                Directory.Delete(temp, recursive: true);
            }
        }

        (int FullReloads, long RowsLoaded, long TargetedRefreshes, int FullSnapshotSelects) small =
            await RunRefusedAsync(2);
        (int FullReloads, long RowsLoaded, long TargetedRefreshes, int FullSnapshotSelects) large =
            await RunRefusedAsync(8);

        Assert.Equal(1, small.FullReloads);
        Assert.Equal(1, large.FullReloads);
        Assert.Equal(1, small.FullSnapshotSelects);
        Assert.Equal(1, large.FullSnapshotSelects);
        Assert.InRange(small.RowsLoaded, fillerCount, fillerCount + 2L * 2);
        Assert.InRange(large.RowsLoaded, fillerCount, fillerCount + 2L * 8);
        Assert.InRange(small.TargetedRefreshes, 2L * 2, 4L * 2);
        Assert.InRange(large.TargetedRefreshes, 2L * 8, 4L * 8);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckEpoch_MovedOriginalConflict_StaleIndexAfterPrecheckRefusesOwnedCandidate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(Path.Combine(notRoot, "Old"));
            Directory.CreateDirectory(Path.Combine(notRoot, "Series", "Sub"));
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Old", "Ch1.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string candidatePath = Path.Combine(notRoot, "Series", "Sub", "Ch1.cbz");
            await File.WriteAllTextAsync(candidatePath, "candidate bytes", ct);

            var counters = new IntegrityCounters();
            await using var scanCache = new LibraryScanCache(counters);
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            try
            {
                (OriginalArchiveIndex? index, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                    await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
                Assert.NotNull(index);
                Assert.NotNull(epoch);
                var logger = new CapturingLogger<LibraryIntegrityChecker>();
                Assert.Equal(
                    ArchiveMutationDecision.Proceed,
                    index!.Evaluate(candidatePath, chapter.Id, false, logger).Action
                );

                LibraryArchiveMutationGate.MarkLibraryMutated([notRoot]);

                // A new/absent target whose file name is not in the row map is still refused once
                // the snapshot version no longer matches the library's completed mutation state.
                string absentNewTarget = Path.Combine(notRoot, "Series", "Sub", "AbsentNew.cbz");
                Assert.False(File.Exists(absentNewTarget));
                string? absentTargetConflict = epoch!.FindMovedOriginalConflict(
                    absentNewTarget,
                    index,
                    chapter.Id
                );
                Assert.NotNull(absentTargetConflict);
                Assert.Contains(
                    "could not be verified as distinct",
                    absentTargetConflict,
                    StringComparison.Ordinal
                );
                Assert.Contains(
                    "predates a completed library-wide mutation",
                    absentTargetConflict,
                    StringComparison.Ordinal
                );
                Assert.True(index.IsStale);

                OriginalArchiveIndex unversioned =
                    InternalTestSeams.CreateUnversionedOriginalArchiveIndex([]);
                string? unversionedConflict = epoch.FindMovedOriginalConflict(
                    absentNewTarget,
                    unversioned,
                    chapter.Id
                );
                Assert.NotNull(unversionedConflict);
                Assert.Contains(
                    "could not be verified as distinct",
                    unversionedConflict,
                    StringComparison.Ordinal
                );
                Assert.Contains("not versioned", unversionedConflict, StringComparison.Ordinal);

                string? nullIndexConflict = epoch.FindMovedOriginalConflict(
                    absentNewTarget,
                    index: null,
                    chapter.Id
                );
                Assert.NotNull(nullIndexConflict);
                Assert.Contains(
                    "original archive index is unavailable",
                    nullIndexConflict,
                    StringComparison.Ordinal
                );

                string? conflict = epoch.FindMovedOriginalConflict(
                    candidatePath,
                    index,
                    chapter.Id
                );
                Assert.NotNull(conflict);
                Assert.Contains(
                    "could not be verified as distinct",
                    conflict,
                    StringComparison.Ordinal
                );
                Assert.True(index.IsStale);
                Assert.True(File.Exists(candidatePath));
                Assert.Equal("candidate bytes", await File.ReadAllTextAsync(candidatePath, ct));
            }
            finally
            {
                await batch.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckEpoch_MovedOriginalConflict_ProtectsUnprotectedMatchAndAllowsOwnOrIgnoredMatch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(Path.Combine(notRoot, "Series"));
            Directory.CreateDirectory(Path.Combine(notRoot, "Old"));
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var ownerChapter = new Chapter
            {
                FileName = "Owner.cbz",
                RelativePath = Path.Combine("Series", "Owner.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            var otherChapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Old", "Ch1.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(ownerChapter);
            manga.Chapters.Add(otherChapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            await File.WriteAllTextAsync(
                Path.Combine(notRoot, "Series", "Owner.cbz"),
                "owner bytes",
                ct
            );
            string candidatePath = Path.Combine(notRoot, "Series", "Ch1.cbz");
            await File.WriteAllTextAsync(candidatePath, "other canonical bytes", ct);

            var counters = new IntegrityCounters();
            await using var scanCache = new LibraryScanCache(counters);
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            try
            {
                (OriginalArchiveIndex? index, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                    await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
                Assert.NotNull(index);
                Assert.NotNull(epoch);

                string? conflict = epoch!.FindMovedOriginalConflict(
                    candidatePath,
                    index!,
                    ownerChapter.Id
                );
                Assert.NotNull(conflict);
                Assert.Contains(
                    "matches protected original archive path",
                    conflict,
                    StringComparison.Ordinal
                );
                Assert.Contains(
                    $"owned by chapter {otherChapter.Id}",
                    conflict,
                    StringComparison.Ordinal
                );

                Assert.Null(
                    epoch.FindMovedOriginalConflict(
                        candidatePath,
                        index,
                        otherChapter.Id,
                        operationTargetsOwnOriginal: true
                    )
                );
                Assert.Null(
                    epoch.FindMovedOriginalConflictIgnoringChapter(
                        candidatePath,
                        index,
                        otherChapter.Id,
                        ownerChapter.Id
                    )
                );
                Assert.True(File.Exists(candidatePath));
                Assert.Equal(
                    "other canonical bytes",
                    await File.ReadAllTextAsync(candidatePath, ct)
                );
            }
            finally
            {
                await batch.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckEpoch_MovedOriginalConflict_NewFilenameProtectedCanonicalMatchRefusesAbsentTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(Path.Combine(notRoot, "Old"));
            Directory.CreateDirectory(Path.Combine(notRoot, "Series"));
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Old", "OldName.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            // Candidate file name "Ch1.cbz" is absent from RowChapterIdsByRowFileName (the row
            // path's file name is "OldName.cbz") and the target does not exist yet, but the path
            // matches the chapter's canonical protected-original entry.
            string candidatePath = Path.Combine(notRoot, "Series", "Ch1.cbz");
            Assert.False(File.Exists(candidatePath));

            var counters = new IntegrityCounters();
            await using var scanCache = new LibraryScanCache(counters);
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            try
            {
                (OriginalArchiveIndex? index, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                    await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
                Assert.NotNull(index);
                Assert.NotNull(epoch);

                string? conflict = epoch!.FindMovedOriginalConflict(
                    candidatePath,
                    index,
                    chapter.Id
                );
                Assert.NotNull(conflict);
                Assert.Contains(
                    "matches protected original archive path",
                    conflict,
                    StringComparison.Ordinal
                );
                Assert.Contains(
                    $"owned by chapter {chapter.Id}",
                    conflict,
                    StringComparison.Ordinal
                );
                Assert.False(File.Exists(candidatePath));
            }
            finally
            {
                await batch.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckEpoch_MovedOriginalConflict_NewFilenameSymlinkAliasMatchRefuses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(Path.Combine(notRoot, "Series"));
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                FileName = "Owner.cbz",
                RelativePath = Path.Combine("Series", "Owner.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string protectedPath = Path.Combine(notRoot, "Series", "Owner.cbz");
            await File.WriteAllTextAsync(protectedPath, "owner bytes", ct);
            string aliasCandidate = Path.Combine(notRoot, "Series", "AliasNew.cbz");
            if (!TryCreateLink(() => File.CreateSymbolicLink(aliasCandidate, protectedPath)))
            {
                return;
            }

            var counters = new IntegrityCounters();
            await using var scanCache = new LibraryScanCache(counters);
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            try
            {
                (OriginalArchiveIndex? index, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                    await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
                Assert.NotNull(index);
                Assert.NotNull(epoch);

                // New file name "AliasNew.cbz" is absent from the row filename map; the alias
                // resolves to the protected original owned by the chapter.
                string? conflict = epoch!.FindMovedOriginalConflict(
                    aliasCandidate,
                    index,
                    chapter.Id
                );
                Assert.NotNull(conflict);
                Assert.Contains(
                    "matches protected original archive path",
                    conflict,
                    StringComparison.Ordinal
                );
                Assert.Contains(
                    $"owned by chapter {chapter.Id}",
                    conflict,
                    StringComparison.Ordinal
                );
                Assert.Equal("owner bytes", await File.ReadAllTextAsync(protectedPath, ct));
            }
            finally
            {
                await batch.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckEpoch_MovedOriginalConflict_InvalidCandidatePoisonedAndDisposedEpochRefuse()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(Path.Combine(notRoot, "Series"));
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                FileName = "Existing.cbz",
                RelativePath = Path.Combine("Series", "Existing.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string newCandidate = Path.Combine(notRoot, "Series", "BrandNew.cbz");
            Assert.False(File.Exists(newCandidate));

            var counters = new IntegrityCounters();
            await using var scanCache = new LibraryScanCache(counters);
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [notRoot, upscaledRoot],
                ct
            );
            try
            {
                (OriginalArchiveIndex? index, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                    await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
                Assert.NotNull(index);
                Assert.NotNull(epoch);

                // Healthy epoch, new file name not in the row map and no matching absent row:
                // no moved-original conflict.
                Assert.Null(epoch!.FindMovedOriginalConflict(newCandidate, index, chapter.Id));

                string? emptyConflict = epoch.FindMovedOriginalConflict(null, index, chapter.Id);
                Assert.NotNull(emptyConflict);
                Assert.Contains("empty or whitespace", emptyConflict, StringComparison.Ordinal);

                string? relativeConflict = epoch.FindMovedOriginalConflict(
                    Path.Combine("relative", "New.cbz"),
                    index,
                    chapter.Id
                );
                Assert.NotNull(relativeConflict);
                Assert.Contains("rooted", relativeConflict, StringComparison.Ordinal);

                string rootOnly = Path.GetPathRoot(notRoot)!;
                string? rootOnlyConflict = epoch.FindMovedOriginalConflict(
                    rootOnly,
                    index,
                    chapter.Id
                );
                Assert.NotNull(rootOnlyConflict);
                Assert.Contains("does not name a file", rootOnlyConflict, StringComparison.Ordinal);

                epoch.Poison();
                Assert.True(epoch.IsPoisoned);
                string? poisonedConflict = epoch.FindMovedOriginalConflict(
                    newCandidate,
                    index,
                    chapter.Id
                );
                Assert.NotNull(poisonedConflict);
                Assert.Contains("poisoned", poisonedConflict, StringComparison.Ordinal);

                epoch.Dispose();
                Assert.True(epoch.IsDisposed);
                string? disposedConflict = epoch.FindMovedOriginalConflict(
                    newCandidate,
                    index,
                    chapter.Id
                );
                Assert.NotNull(disposedConflict);
                Assert.Contains("disposed", disposedConflict, StringComparison.Ordinal);
            }
            finally
            {
                await batch.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryDeleteDuplicateFileGuarded_DuplicateOwnOriginalGuardRefusal_PopulatesReason()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext ctx = _db.CreateContext();
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string notRoot = Path.Combine(temp, "orig");
            string upscaledRoot = Path.Combine(temp, "up");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(Path.Combine(notRoot, "Series"));
            Directory.CreateDirectory(Path.Combine(notRoot, "Old"));
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var ownerChapter = new Chapter
            {
                FileName = "Owner.cbz",
                RelativePath = Path.Combine("Series", "Owner.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            var otherChapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Old", "Ch1.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(ownerChapter);
            manga.Chapters.Add(otherChapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            await ctx.SaveChangesAsync(ct);

            string sourcePath = Path.Combine(notRoot, "Series", "Ch1.cbz");
            string preservedTargetPath = Path.Combine(notRoot, "Series", "Owner.cbz");
            await File.WriteAllTextAsync(sourcePath, "other chapter original", ct);
            await File.WriteAllTextAsync(preservedTargetPath, "owner original", ct);

            var logger = new CapturingLogger<LibraryIntegrityChecker>();
            LibraryIntegrityChecker checker = CreateChecker(ctx, new GenericFileSystem(), logger);

            LibraryIntegrityChecker.GuardedArchiveDeleteOutcome outcome =
                await checker.TryDeleteDuplicateFileGuardedWithOutcomeAsync(
                    sourcePath,
                    preservedTargetPath,
                    ctx,
                    library,
                    null,
                    ownerChapter.Id,
                    sourceTargetsOwnOriginal: true,
                    preservedTargetTargetsOwnOriginal: true,
                    operation: "duplicate original path cleanup",
                    cancellationToken: ct
                );

            Assert.False(outcome.Deleted);
            Assert.False(outcome.Verified);
            Assert.NotNull(outcome.Reason);
            Assert.False(string.IsNullOrWhiteSpace(outcome.Reason));
            Assert.Contains(
                "candidate could not be proven safe",
                outcome.Reason,
                StringComparison.Ordinal
            );
            Assert.Contains(
                $"owned by chapter {otherChapter.Id}",
                outcome.Reason,
                StringComparison.Ordinal
            );
            Assert.True(File.Exists(sourcePath));
            Assert.Equal("other chapter original", await File.ReadAllTextAsync(sourcePath, ct));
            Assert.True(File.Exists(preservedTargetPath));
            Assert.Equal("owner original", await File.ReadAllTextAsync(preservedTargetPath, ct));
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "candidate could not be proven safe",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(sourcePath, StringComparison.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private sealed class CountingCommandInterceptor : DbCommandInterceptor
    {
        private readonly object _gate = new();
        private readonly List<string> _commands = [];

        public IReadOnlyList<string> Commands
        {
            get
            {
                lock (_gate)
                {
                    return _commands.ToList();
                }
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _commands.Clear();
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            lock (_gate)
            {
                _commands.Add(command.CommandText);
            }

            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
                _commands.Add(command.CommandText);
            }

            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            lock (_gate)
            {
                _commands.Add(command.CommandText);
            }

            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
                _commands.Add(command.CommandText);
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// A database shared across several contexts, backed by whichever provider
    /// <c>TEST_DB_PROVIDER</c> selects.
    /// </summary>
    private sealed class SharedSqliteDb : IAsyncDisposable
    {
        private readonly TestDatabase _database = TestDatabaseFactory.Create();

        public ValueTask DisposeAsync() => _database.DisposeAsync();

        public ApplicationDbContext CreateContext()
        {
            return _database.CreateContext();
        }

        public DbContextOptions<ApplicationDbContext> CreateOptions(
            Action<DbContextOptionsBuilder>? configure = null
        )
        {
            var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
            _database.Configure(builder);
            configure?.Invoke(builder);
            return builder.Options;
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
