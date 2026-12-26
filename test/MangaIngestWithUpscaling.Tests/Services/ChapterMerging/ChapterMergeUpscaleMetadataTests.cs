using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins the per-page upscale metadata lifecycle across chapter merge and revert: the merged
///     upscaled archive carries the full paginated marker remapped from its sources' markers, the
///     database rows follow the committed archive state, and a revert slices the old merged
///     marker per restored part (degrading tolerantly for legacy/missing/unreadable markers).
/// </summary>
public class ChapterMergeUpscaleMetadataTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;
    private readonly List<string> _capturedErrors = [];

    private sealed class CapturingLogger(List<string> errors) : ILogger<ChapterMergeCoordinator>
    {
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
            if (logLevel >= LogLevel.Error)
            {
                errors.Add($"{logLevel}: {formatter(state, exception)} {exception}");
            }
        }
    }

    public ChapterMergeUpscaleMetadataTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("merge-upscale-metadata-").FullName;
        _notUpscaledRoot = Path.Combine(_root, "not-upscaled");
        _upscaledRoot = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(_notUpscaledRoot);
        Directory.CreateDirectory(_upscaledRoot);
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
    public async Task MergeUpscaledParts_WritesFullPaginatedMarkerAndSyncsRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IUpscalerJsonHandlingService markerService = CreateMarkerService();
        UpscalerProfile profile = NewProfile();
        (Manga manga, Chapter first, Chapter second) = await SeedUpscaledPartsAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string baseComic = "<ComicInfo><Series>Test Manga</Series><Number>20</Number></ComicInfo>";
        string partComic =
            "<ComicInfo><Series>Test Manga</Series><Number>20.2</Number></ComicInfo>";
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [
                ("base1.png", Encoding.UTF8.GetBytes("normal-base-1")),
                ("base2.png", Encoding.UTF8.GetBytes("normal-base-2")),
            ],
            baseComic
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.2.cbz"),
            [("part1.png", Encoding.UTF8.GetBytes("normal-part-1"))],
            partComic
        );
        string upscaledFirst = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledSecond = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            upscaledFirst,
            [
                ("base1.png", Encoding.UTF8.GetBytes("upscaled-base-1")),
                ("base2.png", Encoding.UTF8.GetBytes("upscaled-base-2")),
            ],
            baseComic
        );
        CreateCbz(
            upscaledSecond,
            [("part1.png", Encoding.UTF8.GetBytes("upscaled-part-1"))],
            partComic
        );

        // The source parts carry distinct per-page metadata; the merged marker must carry the
        // union remapped to the merged page order, not just one part's marker.
        await markerService.WriteUpscalerJsonToChapterAsync(
            upscaledFirst,
            profile,
            [Page(0, "p1-0"), Page(1, "p1-1")],
            ct
        );
        await markerService.WriteUpscalerJsonToChapterAsync(
            upscaledSecond,
            profile,
            [Page(0, "p2-0")],
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db, markerService);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string mergedUpscaledPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        Assert.True(File.Exists(mergedUpscaledPath));
        // Both merged archives rename every page to generated D4 names in merged order;
        // the original page names only reappear when the parts are restored.
        Assert.Equal(["0000.png", "0001.png", "0002.png"], ReadEntryNames(mergedUpscaledPath));
        Assert.Equal(
            ["0000.png", "0001.png", "0002.png"],
            ReadEntryNames(Path.Combine(seriesDir, "Chapter 20.cbz"))
        );
        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz", ct);
        Assert.True(mergedRow.IsUpscaled);

        // The merged archive's marker: three pages in merged order, indexes renumbered 0..2,
        // every source page's identity preserved.
        UpscalerMarkerReadResult mergedMarker = await markerService.ReadUpscalerMarkerAsync(
            mergedUpscaledPath,
            ct
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, mergedMarker.Status);
        Assert.Equal("Profile", mergedMarker.Document!.Name);
        Assert.Equal(2, mergedMarker.Document.ScalingFactor);
        Assert.NotNull(mergedMarker.Document.Pages);
        Assert.Equal(
            ["p1-0", "p1-1", "p2-0"],
            mergedMarker.Document.Pages.Select(p => p.UpscalerVersion).ToArray()
        );
        Assert.Equal([0, 1, 2], mergedMarker.Document.Pages.Select(p => p.PageIndex).ToArray());

        // The committed merge synced the target row's per-page metadata from that marker.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<ChapterPageUpscale> rows = await verify
            .ChapterPageUpscales.Where(row => row.ChapterId == mergedRow.Id)
            .OrderBy(row => row.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(3, rows.Count);
        Assert.Equal(["p1-0", "p1-1", "p2-0"], rows.Select(row => row.UpscalerVersion).ToArray());
        Assert.Equal([0, 1, 2], rows.Select(row => row.PageIndex).ToArray());
        Assert.All(rows, row => Assert.Equal(ScaleFactor.TwoX, row.ScaleFactor));
        Assert.Equal(
            ChapterUpscaleSyncStatus.Synced,
            (
                await verify.ChapterUpscaleSyncStates.SingleAsync(
                    state => state.ChapterId == mergedRow.Id,
                    ct
                )
            ).Status
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertUpscaledMergedChapter_SlicesOldMarkerPerPartAndResyncsRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IUpscalerJsonHandlingService markerService = CreateMarkerService();
        UpscalerProfile profile = NewProfile();
        (Manga manga, _, _) = await SeedUpscaledPartsAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string baseComic = "<ComicInfo><Series>Test Manga</Series><Number>20</Number></ComicInfo>";
        string partComic =
            "<ComicInfo><Series>Test Manga</Series><Number>20.2</Number></ComicInfo>";
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [
                ("base1.png", Encoding.UTF8.GetBytes("normal-base-1")),
                ("base2.png", Encoding.UTF8.GetBytes("normal-base-2")),
            ],
            baseComic
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.2.cbz"),
            [("part1.png", Encoding.UTF8.GetBytes("normal-part-1"))],
            partComic
        );
        string upscaledFirst = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledSecond = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            upscaledFirst,
            [
                ("base1.png", Encoding.UTF8.GetBytes("upscaled-base-1")),
                ("base2.png", Encoding.UTF8.GetBytes("upscaled-base-2")),
            ],
            baseComic
        );
        CreateCbz(
            upscaledSecond,
            [("part1.png", Encoding.UTF8.GetBytes("upscaled-part-1"))],
            partComic
        );
        await markerService.WriteUpscalerJsonToChapterAsync(
            upscaledFirst,
            profile,
            [Page(0, "p1-0"), Page(1, "p1-1")],
            ct
        );
        await markerService.WriteUpscalerJsonToChapterAsync(
            upscaledSecond,
            profile,
            [Page(0, "p2-0")],
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db, markerService);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz", ct);

        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            markerService,
            new ChapterUpscaleSyncService(
                db,
                markerService,
                NullLogger<ChapterUpscaleSyncService>.Instance
            ),
            new ChapterUpscaleMetadataService(db)
        );
        List<Chapter> restored = await revertService
            .RevertMergedChapterAsync(mergedRow, ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(2, restored.Count);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));

        // Each restored upscaled part carries the slice of the old merged marker for its page
        // range, reindexed to the part's own 0..n-1 order.
        UpscalerMarkerReadResult firstMarker = await markerService.ReadUpscalerMarkerAsync(
            Path.Combine(upscaledSeriesDir, "Chapter 20.cbz"),
            ct
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, firstMarker.Status);
        Assert.Equal(
            ["p1-0", "p1-1"],
            firstMarker.Document!.Pages!.Select(p => p.UpscalerVersion).ToArray()
        );
        Assert.Equal([0, 1], firstMarker.Document!.Pages!.Select(p => p.PageIndex).ToArray());

        UpscalerMarkerReadResult secondMarker = await markerService.ReadUpscalerMarkerAsync(
            Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz"),
            ct
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, secondMarker.Status);
        Assert.Equal(
            ["p2-0"],
            secondMarker.Document!.Pages!.Select(p => p.UpscalerVersion).ToArray()
        );
        Assert.Equal([0], secondMarker.Document!.Pages!.Select(p => p.PageIndex).ToArray());

        // The merged row's pages were removed with the row; each restored row re-synced from
        // its own sliced marker.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(
            0,
            await verify.ChapterPageUpscales.CountAsync(r => r.ChapterId == mergedRow.Id, ct)
        );
        List<Chapter> restoredRows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id && c.FileName != "Chapter 21.cbz")
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        Assert.Equal(2, restoredRows.Count);
        Chapter firstRow = restoredRows.Single(c => c.FileName == "Chapter 20.cbz");
        Chapter secondRow = restoredRows.Single(c => c.FileName == "Chapter 20.2.cbz");
        List<ChapterPageUpscale> firstRows = await verify
            .ChapterPageUpscales.Where(row => row.ChapterId == firstRow.Id)
            .OrderBy(row => row.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(["p1-0", "p1-1"], firstRows.Select(row => row.UpscalerVersion).ToArray());
        List<ChapterPageUpscale> secondRows = await verify
            .ChapterPageUpscales.Where(row => row.ChapterId == secondRow.Id)
            .OrderBy(row => row.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(["p2-0"], secondRows.Select(row => row.UpscalerVersion).ToArray());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertUpscaledMergedChapter_WithLegacyMarker_DegradesPagesTolerantly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IUpscalerJsonHandlingService markerService = CreateMarkerService();
        UpscalerProfile profile = NewProfile();
        (Manga manga, _, _) = await SeedUpscaledPartsAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string baseComic = "<ComicInfo><Series>Test Manga</Series><Number>20</Number></ComicInfo>";
        string partComic =
            "<ComicInfo><Series>Test Manga</Series><Number>20.2</Number></ComicInfo>";
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [
                ("base1.png", Encoding.UTF8.GetBytes("normal-base-1")),
                ("base2.png", Encoding.UTF8.GetBytes("normal-base-2")),
            ],
            baseComic
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.2.cbz"),
            [("part1.png", Encoding.UTF8.GetBytes("normal-part-1"))],
            partComic
        );
        string upscaledFirst = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledSecond = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            upscaledFirst,
            [
                ("base1.png", Encoding.UTF8.GetBytes("upscaled-base-1")),
                ("base2.png", Encoding.UTF8.GetBytes("upscaled-base-2")),
            ],
            baseComic
        );
        CreateCbz(
            upscaledSecond,
            [("part1.png", Encoding.UTF8.GetBytes("upscaled-part-1"))],
            partComic
        );
        await markerService.WriteUpscalerJsonToChapterAsync(
            upscaledFirst,
            profile,
            [Page(0, "p1-0"), Page(1, "p1-1")],
            ct
        );
        await markerService.WriteUpscalerJsonToChapterAsync(
            upscaledSecond,
            profile,
            [Page(0, "p2-0")],
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db, markerService);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        // Simulate a pre-per-page-metadata merged archive: replace the full marker with a
        // legacy root-only marker (no pages property).
        string mergedUpscaledPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        WriteLegacyMarker(
            mergedUpscaledPath,
            """{"name":"Profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":80}"""
        );

        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz", ct);

        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            markerService,
            new ChapterUpscaleSyncService(
                db,
                markerService,
                NullLogger<ChapterUpscaleSyncService>.Instance
            ),
            new ChapterUpscaleMetadataService(db)
        );
        List<Chapter> restored = await revertService
            .RevertMergedChapterAsync(mergedRow, ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(2, restored.Count);

        // The legacy root scale (2x) is the only recoverable per-page fact: every restored
        // page degrades to it with unknown identity fields instead of failing the revert.
        UpscalerMarkerReadResult firstMarker = await markerService.ReadUpscalerMarkerAsync(
            Path.Combine(upscaledSeriesDir, "Chapter 20.cbz"),
            ct
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, firstMarker.Status);
        Assert.NotNull(firstMarker.Document!.Pages);
        Assert.Equal(2, firstMarker.Document.Pages!.Count);
        Assert.All(firstMarker.Document.Pages, page =>
        {
            Assert.Equal(ScaleFactor.TwoX, page.ScaleFactor);
            Assert.Null(page.UpscalerVersion);
            Assert.Null(page.ModelFileName);
        });
        Assert.Equal([0, 1], firstMarker.Document!.Pages!.Select(p => p.PageIndex).ToArray());

        UpscalerMarkerReadResult secondMarker = await markerService.ReadUpscalerMarkerAsync(
            Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz"),
            ct
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, secondMarker.Status);
        Assert.Single(secondMarker.Document!.Pages!);
        Assert.Equal(0, secondMarker.Document.Pages![0].PageIndex);

        // The degraded marker still syncs rows: one per restored page, scale 2x, no identity.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> restoredRows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id && c.FileName != "Chapter 21.cbz")
            .ToListAsync(ct);
        Assert.Equal(2, restoredRows.Count);
        foreach (Chapter row in restoredRows)
        {
            List<ChapterPageUpscale> pageRows = await verify
                .ChapterPageUpscales.Where(r => r.ChapterId == row.Id)
                .ToListAsync(ct);
            Assert.NotEmpty(pageRows);
            Assert.All(pageRows, pageRow => Assert.Equal(ScaleFactor.TwoX, pageRow.ScaleFactor));
            Assert.All(pageRows, pageRow => Assert.Null(pageRow.UpscalerVersion));
        }
    }

    private static UpscalerProfile NewProfile() =>
        new()
        {
            Name = "Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 80,
        };

    private static PageUpscaleMetadata Page(int pageIndex, string version) =>
        new()
        {
            PageIndex = pageIndex,
            UpscalerVersion = version,
            ScaleFactor = ScaleFactor.TwoX,
        };

    private static IUpscalerJsonHandlingService CreateMarkerService() =>
        new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );

    private static List<string> ReadEntryNames(string path)
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        return archive
            .Entries.Where(e =>
                !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
            )
            .OrderBy(e => e.FullName, StringComparer.Ordinal)
            .Select(e => e.FullName)
            .ToList();
    }

    private static void WriteLegacyMarker(string path, string json)
    {
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Update);
        ZipArchiveEntry? existing = archive.GetEntry("upscaler.json");
        existing?.Delete();
        ZipArchiveEntry entry = archive.CreateEntry("upscaler.json");
        using Stream stream = entry.Open();
        using StreamWriter writer = new(stream, Encoding.UTF8);
        writer.Write(json);
    }

    private static void CreateCbz(
        string path,
        IReadOnlyList<(string Name, byte[] Bytes)> pages,
        string comicInfoXml
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        ZipArchiveEntry comicEntry = archive.CreateEntry("ComicInfo.xml");
        using (Stream comicStream = comicEntry.Open())
        {
            byte[] xmlBytes = Encoding.UTF8.GetBytes(comicInfoXml);
            comicStream.Write(xmlBytes, 0, xmlBytes.Length);
        }

        foreach ((string name, byte[] bytes) in pages)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream pageStream = entry.Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(name, bytes);
            pageStream.Write(pageBytes, 0, pageBytes.Length);
        }
    }

    private async Task<(Manga Manga, Chapter First, Chapter Second)> SeedUpscaledPartsAsync(
        CancellationToken ct
    )
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        UpscalerProfile profile = NewProfile();
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = _upscaledRoot,
            UpscalerProfile = profile,
            UpscaleOnIngest = true,
            MergeChapterParts = true,
        };
        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            Library = library,
            MergeChapterParts = true,
            ShouldUpscale = true,
        };
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        Chapter first = NewChapter("Chapter 20.cbz", manga, profile);
        Chapter second = NewChapter("Chapter 20.2.cbz", manga, profile);
        // A later, non-part chapter keeps base 20 off the planner's latest-chapter exclusion.
        Chapter latest = NewChapter("Chapter 21.cbz", manga, null);
        context.Chapters.AddRange(first, second, latest);
        await context.SaveChangesAsync(ct);
        return (manga, first, second);
    }

    private static Chapter NewChapter(string fileName, Manga manga, UpscalerProfile? profile) =>
        new()
        {
            FileName = fileName,
            RelativePath = Path.Combine("Test Manga", fileName),
            Manga = manga,
            IsUpscaled = profile is not null,
            UpscalerProfile = profile,
        };

    private async Task<ChapterMergeCoordinator> CreateCoordinatorAsync(
        ApplicationDbContext db,
        IUpscalerJsonHandlingService markerService
    )
    {
        var metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        var merger = new ChapterPartMerger(
            metadata,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );
        var upscale = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscale
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
        return new ChapterMergeCoordinator(
            db,
            merger,
            upscale,
            Substitute.For<ITaskQueue>(),
            metadata,
            PublishingFileSystem.Create(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            new CapturingLogger(_capturedErrors),
            postCommitRecoveryService: null,
            upscalerJsonHandlingService: markerService,
            chapterUpscaleSyncService: new ChapterUpscaleSyncService(
                db,
                markerService,
                NullLogger<ChapterUpscaleSyncService>.Instance
            ),
            pageMetadataService: new ChapterUpscaleMetadataService(db)
        );
    }

    private static ChapterMergeRevertService CreateRevertService(
        ApplicationDbContext db,
        IUpscalerJsonHandlingService markerService,
        IChapterUpscaleSyncService syncService,
        IChapterUpscaleMetadataService pageMetadataService
    )
    {
        var metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        var partMerger = new ChapterPartMerger(
            metadata,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );
        return new ChapterMergeRevertService(
            db,
            partMerger,
            Substitute.For<IChapterChangedNotifier>(),
            markerService,
            Substitute.For<ITaskQueue>(),
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            NullLogger<ChapterMergeRevertService>.Instance,
            postCommitRecoveryService: null,
            chapterUpscaleSyncService: syncService,
            pageMetadataService: pageMetadataService
        );
    }
}
