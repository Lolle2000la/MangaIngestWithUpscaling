using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetVips;
using NSubstitute;
using CompressionFormat = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.CompressionFormat;
using ScaleFactor = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.ScaleFactor;
using UpscalerProfile = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerProfile;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Covers the grayscale-routing recheck service: the claim/stamp protocol, the page-classification
/// routing decisions, the safety gates, and the library-wide walk. Archives and images are real
/// (zip + NetVips-encoded PNG/JPEG/WebP); the database is a real relational test database.
/// </summary>
public class GrayscaleRoutingRecheckServiceTests : IAsyncDisposable
{
    private readonly string _root;
    private readonly string _notUpscaledDir;
    private readonly string _upscaledDir;
    private readonly TestDatabase _database;
    private readonly ITaskQueue _taskQueue;

    public GrayscaleRoutingRecheckServiceTests()
    {
        _root = Directory.CreateTempSubdirectory("grayscale-routing-recheck-").FullName;
        _notUpscaledDir = Path.Combine(_root, "not_upscaled");
        _upscaledDir = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(_notUpscaledDir);
        Directory.CreateDirectory(_upscaledDir);
        _database = TestDatabaseFactory.Create();
        _taskQueue = Substitute.For<ITaskQueue>();
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private GrayscaleRoutingRecheckService CreateService(
        ApplicationDbContext context,
        double threshold = 12.0
    ) =>
        new(
            context,
            _taskQueue,
            Options.Create(new UpscalerConfig { GrayscaleDetectionThreshold = threshold }),
            NullLogger<GrayscaleRoutingRecheckService>.Instance
        );

    private string SourcePathFor(string relativePath = PathRelative) =>
        Path.Combine(_notUpscaledDir, relativePath);

    private string UpscaledPathFor(string relativePath = PathRelative) =>
        Path.Combine(_upscaledDir, relativePath);

    // Compile-time constant so it can back the default parameter of the path helpers. A relative
    // path with a forward separator; Path.Combine resolves it under each root on every platform.
    private const string PathRelative = "Series/Chapter 1.cbz";

    /// <summary>
    /// Seeds a library with one upscaled chapter whose RelativePath is <c>Series/Chapter 1.cbz</c>,
    /// optionally wiring a chapter / manga / library upscaler profile.
    /// </summary>
    private async Task<(Library Library, int ChapterId)> SeedChapterAsync(
        bool withChapterProfile = false,
        bool withMangaProfile = false,
        bool withLibraryProfile = false,
        bool chapterProfileDeleted = false,
        bool libraryProfileDeleted = false,
        bool isUpscaled = true,
        CancellationToken ct = default
    )
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);

        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = _notUpscaledDir,
            UpscaledLibraryPath = _upscaledDir,
        };

        UpscalerProfile? libraryProfile = null;
        if (withLibraryProfile)
        {
            libraryProfile = NewProfile("library", libraryProfileDeleted);
            context.UpscalerProfiles.Add(libraryProfile);
            library.UpscalerProfile = libraryProfile;
        }

        UpscalerProfile? mangaProfile = null;
        if (withMangaProfile)
        {
            mangaProfile = NewProfile("manga");
            context.UpscalerProfiles.Add(mangaProfile);
        }

        UpscalerProfile? chapterProfile = null;
        if (withChapterProfile)
        {
            chapterProfile = NewProfile("chapter", chapterProfileDeleted);
            context.UpscalerProfiles.Add(chapterProfile);
        }

        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        if (mangaProfile is not null)
        {
            manga.UpscalerProfilePreference = mangaProfile;
        }

        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "Chapter 1.cbz",
            RelativePath = PathRelative,
            IsUpscaled = isUpscaled,
        };
        if (chapterProfile is not null)
        {
            chapter.UpscalerProfile = chapterProfile;
        }

        context.AddRange(library, manga, chapter);
        await context.SaveChangesAsync(ct);

        return (library, chapter.Id);
    }

    private static UpscalerProfile NewProfile(string name, bool deleted = false) =>
        new()
        {
            Name = name,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 80,
            Deleted = deleted,
        };

    /// <summary>Writes a stamp row directly, for tests that probe the unchecked/claim states.</summary>
    private async Task SeedStampAsync(
        int chapterId,
        string checkKey,
        GrayscaleRoutingRecheckOutcome outcome,
        DateTime checkedAt,
        string? message = null,
        CancellationToken ct = default
    )
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        context.ChapterGrayscaleRoutingRechecks.Add(
            new ChapterGrayscaleRoutingRecheck
            {
                ChapterId = chapterId,
                CheckKey = checkKey,
                Outcome = outcome,
                CheckedAt = checkedAt,
                Message = message,
            }
        );
        await context.SaveChangesAsync(ct);
    }

    private static void CreateCbz(string path, params (string Name, byte[] Content)[] entries)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name);
            using Stream stream = entry.Open();
            stream.Write(content);
        }
    }

    /// <summary>Writes bytes that are not a valid zip, to exercise the corrupt-archive path.</summary>
    private static void CreateCorruptArchive(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(path, [0x50, 0x41, 0x47, 0x45, 0x44, 0x41, 0x54, 0x41]);
    }

    // A 3-band uniform-gray page: grayscale under both the fixed and the legacy classifier.
    private static byte[] GraySourcePng(int size = 64)
    {
        byte[] pixels = new byte[size * size * 3];
        for (int i = 0; i < pixels.Length; i += 3)
        {
            pixels[i] = 128;
            pixels[i + 1] = 128;
            pixels[i + 2] = 128;
        }

        using Image image = Image.NewFromMemory(pixels, size, size, 3, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".png");
    }

    // A gray page with a small saturated red splash: grayscale under the fixed detector, colour
    // under the legacy max-diff heuristic. The watermark/splash regression shape.
    private static byte[] SplashSourcePng(int size = 100, int splashSize = 5)
    {
        byte[] rgb = new byte[size * size * 3];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            rgb[i] = 128;
            rgb[i + 1] = 128;
            rgb[i + 2] = 128;
        }

        for (int y = 10; y < 10 + splashSize; y++)
        {
            for (int x = 10; x < 10 + splashSize; x++)
            {
                int offset = (y * size + x) * 3;
                rgb[offset] = 255;
                rgb[offset + 1] = 0;
                rgb[offset + 2] = 0;
            }
        }

        using Image image = Image.NewFromMemory(rgb, size, size, 3, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".png");
    }

    // A strongly coloured page: not grayscale under the fixed detector.
    private static byte[] ColorSourcePng(int size = 64)
    {
        byte[] pixels = new byte[size * size * 3];
        for (int i = 0; i < pixels.Length; i += 3)
        {
            pixels[i] = 200;
            pixels[i + 1] = 100;
            pixels[i + 2] = 100;
        }

        using Image image = Image.NewFromMemory(pixels, size, size, 3, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".png");
    }

    // A 1-band PNG output: the header proves mono.
    private static byte[] MonoOutputPng(int size = 64)
    {
        byte[] pixels = new byte[size * size];
        Array.Fill(pixels, (byte)128);
        using Image image = Image.NewFromMemory(pixels, size, size, 1, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".png");
    }

    // A 3-band PNG output: the header proves colour. Content is irrelevant to the routing decision.
    private static byte[] ColorOutputPng(int size = 64)
    {
        byte[] pixels = new byte[size * size * 3];
        Array.Fill(pixels, (byte)100);
        using Image image = Image.NewFromMemory(pixels, size, size, 3, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".png");
    }

    // A WebP output: the header cannot distinguish mono from colour (Indistinguishable).
    private static byte[] WebPOutput(int size = 64)
    {
        byte[] pixels = new byte[size * size * 3];
        Array.Fill(pixels, (byte)120);
        using Image image = Image.NewFromMemory(pixels, size, size, 3, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".webp");
    }

    private sealed class RecordingProgress : IProgress<GrayscaleRoutingRecheckProgress>
    {
        public List<GrayscaleRoutingRecheckProgress> Reports { get; } = [];

        public void Report(GrayscaleRoutingRecheckProgress value) => Reports.Add(value);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GrayscaleSourceWithColorOutput_EnqueuesRepairAndStamps()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        string checkKey = service.GetCurrentCheckKey();

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<RepairUpscaleTask>(t =>
                    t.ChapterId == chapterId && t.ReupscalePageStems.SequenceEqual(new[] { "001" })
                )
            );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.RepairScheduled, stamp.Outcome);
        Assert.Equal(checkKey, stamp.CheckKey);
        Assert.False(await service.HasUncheckedChaptersAsync(library.Id, ct));

        // A second run under the same key must not re-enqueue or rewrite the stamp.
        await service.RecheckLibraryAsync(library, cancellationToken: ct);
        await _taskQueue.Received(1).EnqueueAsync(Arg.Any<RepairUpscaleTask>());
        ChapterGrayscaleRoutingRecheck? stampAfter = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stampAfter);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.RepairScheduled, stampAfter.Outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MonoOutput_IsCleanWithoutEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        // The source would be misrouted if it were read, but a mono output header short-circuits
        // the page before the source is ever decoded.
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", MonoOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Clean, stamp.Outcome);
        Assert.False(await service.HasUncheckedChaptersAsync(library.Id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ColourSourceWithColorOutput_IsCleanWithoutEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        CreateCbz(SourcePathFor(), ("001.png", ColorSourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Clean, stamp.Outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GrayPageWithColorSplashWithColorOutput_SchedulesRepair()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        CreateCbz(SourcePathFor(), ("001.png", SplashSourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<RepairUpscaleTask>(t =>
                    t.ChapterId == chapterId && t.ReupscalePageStems.SequenceEqual(new[] { "001" })
                )
            );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.RepairScheduled, stamp.Outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WebPOutput_SplashSource_SchedulesRepairViaFallback()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        // WebP header is Indistinguishable; the splash source is grayscale under the fixed
        // detector but colour under the legacy one, so the fallback forces the page.
        CreateCbz(SourcePathFor(), ("001.png", SplashSourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.webp", WebPOutput()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<RepairUpscaleTask>(t =>
                    t.ChapterId == chapterId && t.ReupscalePageStems.SequenceEqual(new[] { "001" })
                )
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WebPOutput_PlainGraySource_IsCleanViaFallback()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        // WebP header is Indistinguishable; the plain-gray source is grayscale under both the
        // fixed and the legacy detector, so it was already routed to the mono model: leave it.
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.webp", WebPOutput()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Clean, stamp.Outcome);
    }

    private async Task<int> SeedActiveTaskAsync(
        int chapterId,
        string taskType,
        PersistedTaskStatus status,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        BaseTask task = taskType switch
        {
            nameof(UpscaleTask) => new UpscaleTask { ChapterId = chapterId },
            nameof(RepairUpscaleTask) => new RepairUpscaleTask { ChapterId = chapterId },
            nameof(DetectSplitCandidatesTask) => new DetectSplitCandidatesTask
            {
                ChapterId = chapterId,
            },
            nameof(ApplySplitsTask) => new ApplySplitsTask { ChapterId = chapterId },
            _ => throw new ArgumentOutOfRangeException(nameof(taskType), taskType, null),
        };
        PersistedTask persisted = new() { Data = task, Status = status };
        context.PersistedTasks.Add(persisted);
        await context.SaveChangesAsync(ct);
        return persisted.Id;
    }

    private async Task SetTaskStatusAsync(
        int taskId,
        PersistedTaskStatus status,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        await context
            .PersistedTasks.Where(t => t.Id == taskId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, status), ct);
    }

    /// <summary>
    /// Asserts the chapter was neither stamped nor scheduled: no enqueue call and no stamp row
    /// (a claim that was taken and released also leaves no row behind).
    /// </summary>
    private async Task AssertNoStampNoEnqueueAsync(int chapterId, CancellationToken ct)
    {
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.Null(stamp);
    }

    public static TheoryData<string, PersistedTaskStatus> ActiveChapterTaskCases()
    {
        var data = new TheoryData<string, PersistedTaskStatus>();
        foreach (
            string taskType in new[]
            {
                nameof(UpscaleTask),
                nameof(RepairUpscaleTask),
                nameof(DetectSplitCandidatesTask),
                nameof(ApplySplitsTask),
            }
        )
        {
            foreach (
                PersistedTaskStatus status in new[]
                {
                    PersistedTaskStatus.Pending,
                    PersistedTaskStatus.Processing,
                }
            )
            {
                data.Add(taskType, status);
            }
        }

        return data;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ThresholdChange_RearmsChapterUnderNewKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext contextA = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService serviceA = CreateService(contextA, threshold: 12.0);
        string keyA = serviceA.GetCurrentCheckKey();

        await serviceA.RecheckLibraryAsync(library, cancellationToken: ct);
        await _taskQueue.Received(1).EnqueueAsync(Arg.Any<RepairUpscaleTask>());

        // Same configuration again: the current-key stamp suppresses any new work.
        await serviceA.RecheckLibraryAsync(library, cancellationToken: ct);
        await _taskQueue.Received(1).EnqueueAsync(Arg.Any<RepairUpscaleTask>());

        // A different threshold produces a different key, re-arming the chapter for one more scan.
        await using ApplicationDbContext contextB = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService serviceB = CreateService(contextB, threshold: 5.0);
        string keyB = serviceB.GetCurrentCheckKey();
        Assert.NotEqual(keyA, keyB);

        await serviceB.RecheckLibraryAsync(library, cancellationToken: ct);
        await _taskQueue.Received(2).EnqueueAsync(Arg.Any<RepairUpscaleTask>());

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(keyB, stamp.CheckKey);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.RepairScheduled, stamp.Outcome);

        // And the new key now suppresses further work.
        await serviceB.RecheckLibraryAsync(library, cancellationToken: ct);
        await _taskQueue.Received(2).EnqueueAsync(Arg.Any<RepairUpscaleTask>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(ActiveChapterTaskCases))]
    public async Task ActiveChapterTask_SkipsChapter_ThenResumesWhenTaskFinishes(
        string taskType,
        PersistedTaskStatus status
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        int taskId = await SeedActiveTaskAsync(chapterId, taskType, status, ct);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        // Skipped without claiming or stamping while the task is active.
        await AssertNoStampNoEnqueueAsync(chapterId, ct);

        // Once the task is no longer active, the next run schedules the repair.
        await SetTaskStatusAsync(taskId, PersistedTaskStatus.Canceled, ct);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<RepairUpscaleTask>(t => t.ChapterId == chapterId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CompletedChapterTask_DoesNotBlockRecheck()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        // A completed task is not active: the chapter must still be rechecked and scheduled.
        await SeedActiveTaskAsync(
            chapterId,
            nameof(RepairUpscaleTask),
            PersistedTaskStatus.Completed,
            ct
        );

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue.Received(1).EnqueueAsync(Arg.Any<RepairUpscaleTask>());
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.RepairScheduled, stamp.Outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ActiveTaskAppearsBeforeClaimInsert_ReleasesClaimNoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        // A clean fixture (mono output header short-circuits before the source is decoded) so
        // there are no forced stems and the forced-repair guard never runs. If the early
        // post-claim guard in ProcessChapterAsync were removed, this test would fail: the clean
        // path would simply stamp Clean instead of releasing the claim unstamped.
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", MonoOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        // Race: an active chapter task is committed after the candidate precomputation but before
        // the claim insert lands. The post-claim guard must release the claim without stamping.
        // The guard flag seeds the task only on the first claim insert; the rerun must not reseed.
        bool seeded = false;
        int seededTaskId = 0;
        service.BeforeClaimInsertForTests = async chId =>
        {
            if (seeded)
            {
                return;
            }
            seeded = true;
            seededTaskId = await SeedActiveTaskAsync(
                chId,
                nameof(UpscaleTask),
                PersistedTaskStatus.Pending,
                ct
            );
        };

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        // The claim was taken then released by the post-claim guard: no stamp, no enqueue.
        await AssertNoStampNoEnqueueAsync(chapterId, ct);

        // Once the task is no longer active, the next run completes the clean stamp without
        // enqueueing. A fresh context is required: the released claim row is deleted by
        // ExecuteDelete, which leaves the inserted claim entity tracked on the first context, and
        // re-inserting a row with the same ChapterId there would collide with the still-tracked
        // instance.
        await SetTaskStatusAsync(seededTaskId, PersistedTaskStatus.Canceled, ct);
        await using ApplicationDbContext context2 = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service2 = CreateService(context2);
        await service2.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Clean, stamp.Outcome);
        Assert.Equal(service2.GetCurrentCheckKey(), stamp.CheckKey);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ActiveTaskAppearsAfterAnalysis_ReleasesClaimNoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        // Race: an active chapter task is committed after page analysis but before the repair is
        // scheduled. The guard inside ScheduleForcedRepairAsync must release the claim without
        // stamping. The guard flag seeds the task only on the first analysis.
        bool seeded = false;
        int seededTaskId = 0;
        service.AfterAnalysisForTests = async (chId, cancel) =>
        {
            if (seeded)
            {
                return;
            }
            seeded = true;
            seededTaskId = await SeedActiveTaskAsync(
                chId,
                nameof(RepairUpscaleTask),
                PersistedTaskStatus.Pending,
                cancel
            );
        };

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        // The claim was taken then released by the ScheduleForcedRepairAsync guard: no stamp.
        await AssertNoStampNoEnqueueAsync(chapterId, ct);

        // Once the task is no longer active, the next run schedules the repair and stamps. A fresh
        // context is required (see the BeforeClaimInsert test for why reusing it would collide).
        await SetTaskStatusAsync(seededTaskId, PersistedTaskStatus.Canceled, ct);
        await using ApplicationDbContext context2 = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service2 = CreateService(context2);
        await service2.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<RepairUpscaleTask>(t => t.ChapterId == chapterId));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.RepairScheduled, stamp.Outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MissingSourceFile_NoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        // Only the upscaled archive exists; the source is absent.
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MissingUpscaledFile_NoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CorruptSourceArchive_ClaimReleasedNoStamp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCorruptArchive(SourcePathFor());
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        // The claim was taken then released, so no row survives.
        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CorruptUpscaledArchive_ClaimReleasedNoStamp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCorruptArchive(UpscaledPathFor());

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EqualLibraryRoots_NoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        // Point the upscaled root at the not-upscaled root: the safety check must refuse.
        await using ApplicationDbContext update = await _database.CreateContextAsync(ct);
        await update
            .Libraries.Where(l => l.Id == library.Id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(l => l.UpscaledLibraryPath, _notUpscaledDir),
                ct
            );

        // Both roots resolve to the same file, which exists.
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SymlinkedUpscaledRootToNotUpscaledRoot_NoStampNoEnqueue()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        string linkPath = Path.Combine(_root, "upscaled-link");
        if (!TryCreateDirectoryLink(linkPath, _notUpscaledDir))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        // Point the upscaled root at a symlink to the not-upscaled root: the roots are aliases,
        // and the "original" file would appear upscaled. The safety check must refuse.
        await using ApplicationDbContext update = await _database.CreateContextAsync(ct);
        await update
            .Libraries.Where(l => l.Id == library.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.UpscaledLibraryPath, linkPath), ct);

        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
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
    [Trait("Category", "Unit")]
    public async Task UnreadableUpscaledHeader_NoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        // A valid zip whose page entry is not a decodable image: the header read fails.
        CreateCbz(UpscaledPathFor(), ("001.png", [1, 2, 3, 4, 5]));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UnreadableSourceBytes_NoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        // The upscaled header is readable (colour), but the source page bytes are not an image.
        CreateCbz(SourcePathFor(), ("001.png", [9, 8, 7, 6]));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PageStemsDiffer_NoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        // The source holds a page the upscaled archive lacks; left to the normal repair path.
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()), ("002.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DuplicatePageStems_NoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        // Two source entries share the stem "001"; a stem-based repair cannot target one safely.
        CreateCbz(SourcePathFor(), ("a/001.png", GraySourcePng()), ("b/001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ForcedPageWithoutAnyProfile_StampsSkippedNoProfile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // No chapter / manga / library profile at all.
        (Library library, int chapterId) = await SeedChapterAsync(ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.SkippedNoProfile, stamp.Outcome);
        Assert.False(string.IsNullOrEmpty(stamp.Message));
        Assert.True(stamp.Message!.Length <= ChapterGrayscaleRoutingRecheck.MaxMessageLength);

        // A second run under the same key does not rescan or enqueue.
        await service.RecheckLibraryAsync(library, cancellationToken: ct);
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeletedChapterProfile_FallsBackToUsableLibraryProfile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(
            withChapterProfile: true,
            chapterProfileDeleted: true,
            withLibraryProfile: true,
            ct: ct
        );
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        // The chapter's profile is soft-deleted, so the usable library profile is used instead.
        await using ApplicationDbContext query = await _database.CreateContextAsync(ct);
        UpscalerProfile? libraryProfile = await query
            .UpscalerProfiles.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Name == "library", ct);
        Assert.NotNull(libraryProfile);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<RepairUpscaleTask>(t =>
                    t.ChapterId == chapterId && t.UpscalerProfileId == libraryProfile.Id
                )
            );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.RepairScheduled, stamp.Outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AllProfilesDeleted_StampsSkippedNoProfile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(
            withChapterProfile: true,
            chapterProfileDeleted: true,
            withLibraryProfile: true,
            libraryProfileDeleted: true,
            ct: ct
        );
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.SkippedNoProfile, stamp.Outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpscaledFileChangedMidScan_NoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        // Append to the upscaled file after the analysis so its signature changes mid-scan.
        service.AfterAnalysisForTests = (chId, cancel) =>
        {
            File.AppendAllText(UpscaledPathFor(), "extra");
            return Task.CompletedTask;
        };

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChapterRowChangedMidScan_NoStampNoEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        // Mutate the chapter row after the analysis so the verify step sees a change.
        service.AfterAnalysisForTests = async (chId, cancel) =>
        {
            await using ApplicationDbContext other = await _database.CreateContextAsync(cancel);
            await other
                .Chapters.Where(c => c.Id == chId)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(c => c.RelativePath, "Series/Changed.cbz"),
                    cancel
                );
        };

        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await AssertNoStampNoEnqueueAsync(chapterId, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueFailure_ReleasesClaimThenRetrySucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        // First attempt: the queue throws, so no stamp may survive.
        _taskQueue
            .EnqueueAsync(Arg.Any<RepairUpscaleTask>())
            .Returns(_ => throw new IOException("enqueue boom"));
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, cancellationToken: ct);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.Null(stamp);

        // Second attempt with a working queue: the chapter is still a candidate and gets stamped.
        _taskQueue.ClearReceivedCalls();
        _taskQueue.EnqueueAsync(Arg.Any<RepairUpscaleTask>()).Returns(Task.CompletedTask);
        await using ApplicationDbContext context2 = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service2 = CreateService(context2);
        await service2.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<RepairUpscaleTask>(t => t.ChapterId == chapterId));
        ChapterGrayscaleRoutingRecheck? stamped = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamped);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.RepairScheduled, stamped.Outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryClaimAsync_InitialClaim_WritesClaimedRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId) = await SeedChapterAsync(ct: ct);
        string key = GrayscaleRoutingRecheckKey.Build(12.0);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        GrayscaleRoutingRecheckClaimResult result = await service.TryClaimAsync(chapterId, key, ct);

        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.Claimed, result.Status);
        Assert.NotNull(result.ClaimedAt);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? row = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(row);
        Assert.Equal(key, row.CheckKey);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Claimed, row.Outcome);
        Assert.Equal(result.ClaimedAt, row.CheckedAt);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryClaimAsync_FreshSameKeyClaim_IsAlreadyClaimed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId) = await SeedChapterAsync(ct: ct);
        string key = GrayscaleRoutingRecheckKey.Build(12.0);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        GrayscaleRoutingRecheckClaimResult first = await service.TryClaimAsync(chapterId, key, ct);
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.Claimed, first.Status);

        GrayscaleRoutingRecheckClaimResult second = await service.TryClaimAsync(chapterId, key, ct);
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.AlreadyClaimed, second.Status);
        Assert.Null(second.ClaimedAt);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryClaimAsync_TerminalSameKeyStamp_IsAlreadyStamped()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId) = await SeedChapterAsync(ct: ct);
        string key = GrayscaleRoutingRecheckKey.Build(12.0);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        GrayscaleRoutingRecheckClaimResult first = await service.TryClaimAsync(chapterId, key, ct);
        bool completed = await service.CompleteClaimAsync(
            chapterId,
            key,
            first.ClaimedAt!.Value,
            GrayscaleRoutingRecheckOutcome.Clean,
            null,
            ct
        );
        Assert.True(completed);

        GrayscaleRoutingRecheckClaimResult second = await service.TryClaimAsync(chapterId, key, ct);
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.AlreadyStamped, second.Status);
        Assert.Null(second.ClaimedAt);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryClaimAsync_StaleClaim_IsTakenOverWithFreshToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId) = await SeedChapterAsync(ct: ct);
        string key = GrayscaleRoutingRecheckKey.Build(12.0);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        GrayscaleRoutingRecheckClaimResult first = await service.TryClaimAsync(chapterId, key, ct);
        DateTime token1 = first.ClaimedAt!.Value;

        await AgeClaimAsync(chapterId, ct);

        GrayscaleRoutingRecheckClaimResult second = await service.TryClaimAsync(chapterId, key, ct);
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.Claimed, second.Status);
        Assert.NotNull(second.ClaimedAt);
        Assert.NotEqual(token1, second.ClaimedAt);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? row = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(row);
        Assert.Equal(second.ClaimedAt, row.CheckedAt);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Claimed, row.Outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryClaimAsync_DifferentKey_ReplacesAtomicallyAndOldTokenIsDead()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId) = await SeedChapterAsync(ct: ct);
        string oldKey = GrayscaleRoutingRecheckKey.Build(12.0);
        string newKey = GrayscaleRoutingRecheckKey.Build(5.0);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        GrayscaleRoutingRecheckClaimResult old = await service.TryClaimAsync(chapterId, oldKey, ct);
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.Claimed, old.Status);

        // A fresh live claim under the old key is someone else's in-flight scan: the new key must
        // NOT replace it, or two live scans under different keys would race to enqueue.
        GrayscaleRoutingRecheckClaimResult freshOtherKey = await service.TryClaimAsync(
            chapterId,
            newKey,
            ct
        );
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.AlreadyClaimed, freshOtherKey.Status);
        Assert.Null(freshOtherKey.ClaimedAt);

        await using ApplicationDbContext verifyStillOld = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? rowStillOld = await verifyStillOld
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(rowStillOld);
        Assert.Equal(oldKey, rowStillOld.CheckKey);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Claimed, rowStillOld.Outcome);

        // The old owner finishes with a terminal stamp; only then may the new key replace it.
        bool completedOld = await service.CompleteClaimAsync(
            chapterId,
            oldKey,
            old.ClaimedAt!.Value,
            GrayscaleRoutingRecheckOutcome.Clean,
            null,
            ct
        );
        Assert.True(completedOld);

        GrayscaleRoutingRecheckClaimResult replaced = await service.TryClaimAsync(
            chapterId,
            newKey,
            ct
        );
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.Claimed, replaced.Status);
        Assert.NotNull(replaced.ClaimedAt);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? row = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(row);
        Assert.Equal(newKey, row.CheckKey);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Claimed, row.Outcome);

        // The old key and token can no longer complete or release the replaced row.
        bool completedOldAfter = await service.CompleteClaimAsync(
            chapterId,
            oldKey,
            old.ClaimedAt!.Value,
            GrayscaleRoutingRecheckOutcome.Clean,
            null,
            ct
        );
        Assert.False(completedOldAfter);
        bool releasedOld = await service.ReleaseClaimAsync(
            chapterId,
            oldKey,
            old.ClaimedAt!.Value,
            ct
        );
        Assert.False(releasedOld);

        ChapterGrayscaleRoutingRecheck? rowAfter = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(rowAfter);
        Assert.Equal(newKey, rowAfter.CheckKey);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryClaimAsync_StaleOldKeyClaim_IsReplacedByNewKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId) = await SeedChapterAsync(ct: ct);
        string oldKey = GrayscaleRoutingRecheckKey.Build(12.0);
        string newKey = GrayscaleRoutingRecheckKey.Build(5.0);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        GrayscaleRoutingRecheckClaimResult old = await service.TryClaimAsync(chapterId, oldKey, ct);
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.Claimed, old.Status);

        // Age the old-key claim past the staleness window: its owner is treated as dead, so the
        // new key may take the row over even though the outcome is still Claimed.
        await AgeClaimAsync(chapterId, ct);

        GrayscaleRoutingRecheckClaimResult replaced = await service.TryClaimAsync(
            chapterId,
            newKey,
            ct
        );
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.Claimed, replaced.Status);
        Assert.NotNull(replaced.ClaimedAt);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? row = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(row);
        Assert.Equal(newKey, row.CheckKey);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Claimed, row.Outcome);

        // The dead old owner's token cannot complete or release the replaced row.
        bool completedOld = await service.CompleteClaimAsync(
            chapterId,
            oldKey,
            old.ClaimedAt!.Value,
            GrayscaleRoutingRecheckOutcome.Clean,
            null,
            ct
        );
        Assert.False(completedOld);
        bool releasedOld = await service.ReleaseClaimAsync(
            chapterId,
            oldKey,
            old.ClaimedAt!.Value,
            ct
        );
        Assert.False(releasedOld);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryClaimAsync_AfterTakeover_OldTokenCannotCompleteOrRelease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId) = await SeedChapterAsync(ct: ct);
        string key = GrayscaleRoutingRecheckKey.Build(12.0);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        GrayscaleRoutingRecheckClaimResult first = await service.TryClaimAsync(chapterId, key, ct);
        DateTime token1 = first.ClaimedAt!.Value;

        await AgeClaimAsync(chapterId, ct);
        GrayscaleRoutingRecheckClaimResult second = await service.TryClaimAsync(chapterId, key, ct);
        DateTime token2 = second.ClaimedAt!.Value;

        bool completedOld = await service.CompleteClaimAsync(
            chapterId,
            key,
            token1,
            GrayscaleRoutingRecheckOutcome.Clean,
            null,
            ct
        );
        Assert.False(completedOld);
        bool releasedOld = await service.ReleaseClaimAsync(chapterId, key, token1, ct);
        Assert.False(releasedOld);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? row = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(row);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.Claimed, row.Outcome);
        Assert.Equal(token2, row.CheckedAt);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryClaimAsync_UniqueInsertConflict_ReReadsCompetitorSafely()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId) = await SeedChapterAsync(ct: ct);
        string key = GrayscaleRoutingRecheckKey.Build(12.0);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        // A competing context inserts the same chapter row (a fresh same-key claim) first.
        service.BeforeClaimInsertForTests = async chId =>
        {
            await using ApplicationDbContext other = await _database.CreateContextAsync(ct);
            other.ChapterGrayscaleRoutingRechecks.Add(
                new ChapterGrayscaleRoutingRecheck
                {
                    ChapterId = chId,
                    CheckKey = key,
                    Outcome = GrayscaleRoutingRecheckOutcome.Claimed,
                    CheckedAt = DateTime.UtcNow,
                }
            );
            await other.SaveChangesAsync(ct);
        };

        // The insert races, the failed row is detached, and the re-read sees the competitor:
        // no unhandled exception and no poisoned context.
        GrayscaleRoutingRecheckClaimResult result = await service.TryClaimAsync(chapterId, key, ct);
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.AlreadyClaimed, result.Status);
        Assert.Null(result.ClaimedAt);

        // The context is still usable: a subsequent claim against the same row is consistent.
        GrayscaleRoutingRecheckClaimResult again = await service.TryClaimAsync(chapterId, key, ct);
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.AlreadyClaimed, again.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryRenewClaimAsync_AfterTakeover_OldTokenReportsLost()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId) = await SeedChapterAsync(ct: ct);
        string key = GrayscaleRoutingRecheckKey.Build(12.0);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        GrayscaleRoutingRecheckClaimResult first = await service.TryClaimAsync(chapterId, key, ct);
        DateTime token1 = first.ClaimedAt!.Value;

        // Renewing the live claim succeeds and yields a new token.
        DateTime? renewedLive = await service.TryRenewClaimAsync(chapterId, key, token1, ct);
        Assert.NotNull(renewedLive);
        Assert.NotEqual(token1, renewedLive);

        // Age the (now renewed) claim and take it over.
        await AgeClaimAsync(chapterId, ct);
        GrayscaleRoutingRecheckClaimResult second = await service.TryClaimAsync(chapterId, key, ct);
        Assert.Equal(GrayscaleRoutingRecheckClaimStatus.Claimed, second.Status);

        // The original token is stale: renewing with it reports the claim as lost.
        DateTime? renewedOld = await service.TryRenewClaimAsync(chapterId, key, token1, ct);
        Assert.Null(renewedOld);

        // The current token still renews.
        DateTime? renewedNew = await service.TryRenewClaimAsync(
            chapterId,
            key,
            second.ClaimedAt!.Value,
            ct
        );
        Assert.NotNull(renewedNew);
    }

    /// <summary>Ages the chapter's claim row past the staleness window so a takeover is possible.</summary>
    private async Task AgeClaimAsync(int chapterId, CancellationToken ct)
    {
        DateTime stale = DateTime.UtcNow.Add(
            -GrayscaleRoutingRecheckService.ClaimStaleAfter - TimeSpan.FromMinutes(5)
        );
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        await context
            .ChapterGrayscaleRoutingRechecks.Where(r => r.ChapterId == chapterId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CheckedAt, stale), ct);
    }

    /// <summary>Replaces the chapter's stamp row with the given state (delete + insert).</summary>
    private async Task SetStampStateAsync(
        int chapterId,
        string checkKey,
        GrayscaleRoutingRecheckOutcome outcome,
        DateTime checkedAt,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        await context
            .ChapterGrayscaleRoutingRechecks.Where(r => r.ChapterId == chapterId)
            .ExecuteDeleteAsync(ct);
        context.ChapterGrayscaleRoutingRechecks.Add(
            new ChapterGrayscaleRoutingRecheck
            {
                ChapterId = chapterId,
                CheckKey = checkKey,
                Outcome = outcome,
                CheckedAt = checkedAt,
            }
        );
        await context.SaveChangesAsync(ct);
    }

    /// <summary>Seeds an upscaled, unstamped chapter in a second library; returns its id.</summary>
    private async Task<int> SeedOtherLibraryUpscaledChapterAsync(CancellationToken ct)
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        string otherNotUpscaled = Path.Combine(_root, "other_not_upscaled");
        string otherUpscaled = Path.Combine(_root, "other_upscaled");
        Directory.CreateDirectory(otherNotUpscaled);
        Directory.CreateDirectory(otherUpscaled);
        Library library = new()
        {
            Name = "Other",
            NotUpscaledLibraryPath = otherNotUpscaled,
            UpscaledLibraryPath = otherUpscaled,
        };
        Manga manga = new() { PrimaryTitle = "Other", Library = library };
        Chapter chapter = new()
        {
            Manga = manga,
            FileName = "c.cbz",
            RelativePath = "Other/c.cbz",
            IsUpscaled = true,
        };
        context.AddRange(library, manga, chapter);
        await context.SaveChangesAsync(ct);
        return chapter.Id;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HasUncheckedChaptersAsync_ReflectsEachStampState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(ct: ct);
        string key = GrayscaleRoutingRecheckKey.Build(12.0);
        DateTime fresh = DateTime.UtcNow;
        DateTime stale = DateTime.UtcNow.AddMinutes(-20);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);

        // Upscaled and unstamped: unchecked.
        Assert.True(await service.HasUncheckedChaptersAsync(library.Id, ct));

        // Every terminal current-key outcome counts as checked.
        foreach (
            GrayscaleRoutingRecheckOutcome terminal in new[]
            {
                GrayscaleRoutingRecheckOutcome.Clean,
                GrayscaleRoutingRecheckOutcome.RepairScheduled,
                GrayscaleRoutingRecheckOutcome.SkippedNoProfile,
            }
        )
        {
            await SetStampStateAsync(chapterId, key, terminal, fresh, ct);
            Assert.False(await service.HasUncheckedChaptersAsync(library.Id, ct));
        }

        // An old-key stamp does not count: unchecked.
        await SetStampStateAsync(
            chapterId,
            GrayscaleRoutingRecheckKey.Build(5.0),
            GrayscaleRoutingRecheckOutcome.Clean,
            fresh,
            ct
        );
        Assert.True(await service.HasUncheckedChaptersAsync(library.Id, ct));

        // A fresh current-key claim counts as checked (someone is scanning it).
        await SetStampStateAsync(chapterId, key, GrayscaleRoutingRecheckOutcome.Claimed, fresh, ct);
        Assert.False(await service.HasUncheckedChaptersAsync(library.Id, ct));

        // A stale current-key claim counts as unchecked (the owner died).
        await SetStampStateAsync(chapterId, key, GrayscaleRoutingRecheckOutcome.Claimed, stale, ct);
        Assert.True(await service.HasUncheckedChaptersAsync(library.Id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HasUncheckedChaptersAsync_IgnoresNonUpscaledChapters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _) = await SeedChapterAsync(isUpscaled: false, ct: ct);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        Assert.False(await service.HasUncheckedChaptersAsync(library.Id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HasUncheckedChaptersAsync_IgnoresOtherLibrary()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(ct: ct);
        string key = GrayscaleRoutingRecheckKey.Build(12.0);
        await SetStampStateAsync(
            chapterId,
            key,
            GrayscaleRoutingRecheckOutcome.Clean,
            DateTime.UtcNow,
            ct
        );

        // An upscaled, unstamped chapter in a different library must not leak into this result.
        await SeedOtherLibraryUpscaledChapterAsync(ct);

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        Assert.False(await service.HasUncheckedChaptersAsync(library.Id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TwoServiceInstancesSameKey_EnqueueOnlyOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);
        CreateCbz(SourcePathFor(), ("001.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ("001.png", ColorOutputPng()));

        await using ApplicationDbContext context1 = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service1 = CreateService(context1);
        await service1.RecheckLibraryAsync(library, cancellationToken: ct);

        // A second, independent service instance under the same key must not repeat the work.
        await using ApplicationDbContext context2 = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service2 = CreateService(context2);
        await service2.RecheckLibraryAsync(library, cancellationToken: ct);

        await _taskQueue.Received(1).EnqueueAsync(Arg.Any<RepairUpscaleTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Progress_ReportsFinalCountsAndTruncatesLongMessage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId) = await SeedChapterAsync(withChapterProfile: true, ct: ct);

        // A very long stem forces the repair message past MaxMessageLength.
        string longStem = new('a', 600);
        CreateCbz(SourcePathFor(), ($"{longStem}.png", GraySourcePng()));
        CreateCbz(UpscaledPathFor(), ($"{longStem}.png", ColorOutputPng()));

        RecordingProgress progress = new();
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        GrayscaleRoutingRecheckService service = CreateService(context);
        await service.RecheckLibraryAsync(library, progress, ct);

        // The final report covers every candidate: Current == Total == the candidate count.
        Assert.NotEmpty(progress.Reports);
        GrayscaleRoutingRecheckProgress last = progress.Reports[^1];
        Assert.Equal(1, last.Total);
        Assert.Equal(1, last.Current);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterGrayscaleRoutingRecheck? stamp = await verify
            .ChapterGrayscaleRoutingRechecks.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ChapterId == chapterId, ct);
        Assert.NotNull(stamp);
        Assert.Equal(GrayscaleRoutingRecheckOutcome.RepairScheduled, stamp.Outcome);
        Assert.NotNull(stamp.Message);
        Assert.True(stamp.Message!.Length <= ChapterGrayscaleRoutingRecheck.MaxMessageLength);
    }
}
