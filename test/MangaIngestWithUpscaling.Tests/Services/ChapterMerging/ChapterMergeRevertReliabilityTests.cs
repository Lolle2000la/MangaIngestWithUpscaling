using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

public class ChapterMergeRevertReliabilityTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public ChapterMergeRevertReliabilityTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("revert-reliability-").FullName;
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
    public async Task MergeThenRevert_RestoresExactOriginalPagesNamesComicInfoAndRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string comic1 =
            "<ComicInfo><Series>Test Manga</Series><Number>20.1</Number><Writer>Author One</Writer></ComicInfo>";
        string comic2 =
            "<ComicInfo><Series>Test Manga</Series><Number>20.2</Number><Writer>Author Two</Writer></ComicInfo>";
        byte[] p1a = Encoding.UTF8.GetBytes("part1-page-a");
        byte[] p1b = Encoding.UTF8.GetBytes("part1-page-b");
        byte[] p2a = Encoding.UTF8.GetBytes("part2-page-a");
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.1.cbz"),
            [("p1a.png", p1a), ("p1b.png", p1b)],
            comic1
        );
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), [("p2a.jpg", p2a)], comic2);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        Assert.True(File.Exists(mergedPath));
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.FileName == "Chapter 20.cbz", ct);
        MergedChapterInfo info = await db.MergedChapterInfos.SingleAsync(
            m => m.ChapterId == mergedRow.Id,
            ct
        );
        Assert.Equal(["20.1", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.All(info.OriginalParts, part =>
        {
            Assert.False(string.IsNullOrWhiteSpace(part.OperationId));
            Assert.False(string.IsNullOrWhiteSpace(part.OriginalRelativePath));
            Assert.False(string.IsNullOrWhiteSpace(part.ContentHash));
            Assert.False(string.IsNullOrWhiteSpace(part.OriginalComicInfoXml));
        });

        var taskQueue = Substitute.For<ITaskQueue>();
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            taskQueue,
            scheduler: CreateFailingScheduler("queue failure")
        );

        List<Chapter> restored = await revertService.RevertMergedChapterAsync(mergedRow, ct);

        Assert.Equal(2, restored.Count);
        Assert.False(File.Exists(mergedPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );

        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        Assert.True(File.Exists(restored1));
        Assert.True(File.Exists(restored2));
        AssertCbz(restored1, [("p1a.png", p1a), ("p1b.png", p1b)], comic1);
        AssertCbz(restored2, [("p2a.jpg", p2a)], comic2);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id)
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        Assert.Equal(
            ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
            rows.Select(r => r.FileName)
        );
        Assert.Equal(Path.Combine("Test Manga", "Chapter 20.1.cbz"), rows[0].RelativePath);
        Assert.Equal(Path.Combine("Test Manga", "Chapter 20.2.cbz"), rows[1].RelativePath);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Revert_LegacyOutOfOrderPartsWithEmptyPageNames_RestoresPagesInPageRangeOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        Chapter mergedRow;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            mergedRow = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.Add(mergedRow);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = mergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.cbz",
                            ChapterNumber = "20",
                            PageNames = [],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            PageNames = [],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                            OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            PageNames = [],
                            StartPageIndex = 2,
                            EndPageIndex = 2,
                            OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        byte[] pageA = Encoding.UTF8.GetBytes("page-for-base");
        byte[] pageB = Encoding.UTF8.GetBytes("page-for-20-2");
        byte[] pageC = Encoding.UTF8.GetBytes("page-for-20-1");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            [("0000.png", pageA), ("0001.png", pageB), ("0002.png", pageC)],
            "<ComicInfo><Series>Test Manga</Series><Number>20</Number></ComicInfo>"
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == mergedRow.Id, ct);
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            Substitute.For<ITaskQueue>()
        );

        List<Chapter> restored = await revertService.RevertMergedChapterAsync(loaded, ct);

        Assert.Equal(
            ["Chapter 20.cbz", "Chapter 20.2.cbz", "Chapter 20.1.cbz"],
            restored.Select(chapter => chapter.FileName)
        );
        AssertCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), [("0000.png", pageB)], null);
        AssertCbz(Path.Combine(seriesDir, "Chapter 20.1.cbz"), [("0000.png", pageC)], null);
        AssertCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), [("0000.png", pageA)], null);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id)
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        Assert.Equal(
            ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 20.cbz"],
            rows.Select(row => row.FileName)
        );
        Assert.All(rows, row =>
        {
            Assert.Equal(Path.Combine("Test Manga", row.FileName), row.RelativePath);
        });
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeThenRevert_BaseInPlaceMerge_RestoresBaseAndPartAtMergedPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string baseComic =
            "<ComicInfo><Series>Test Manga</Series><Number>20</Number><Writer>Base Author</Writer></ComicInfo>";
        string partComic =
            "<ComicInfo><Series>Test Manga</Series><Number>20.2</Number><Writer>Part Author</Writer></ComicInfo>";
        byte[] base1 = Encoding.UTF8.GetBytes("base-page-1");
        byte[] base2 = Encoding.UTF8.GetBytes("base-page-2");
        byte[] part1 = Encoding.UTF8.GetBytes("part2-page-1");
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [("base1.png", base1), ("base2.png", base2)],
            baseComic
        );
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), [("part1.jpg", part1)], partComic);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        Assert.True(File.Exists(mergedPath));
        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz", ct);
        MergedChapterInfo info = await db.MergedChapterInfos.SingleAsync(
            m => m.ChapterId == mergedRow.Id,
            ct
        );
        Assert.Equal(["20", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            ["Chapter 20.cbz", "Chapter 20.2.cbz"],
            info.OriginalParts.Select(p => p.FileName)
        );
        Assert.Equal(baseComic, info.OriginalParts[0].OriginalComicInfoXml);
        Assert.Equal(partComic, info.OriginalParts[1].OriginalComicInfoXml);

        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            Substitute.For<ITaskQueue>()
        );

        List<Chapter> restored = await revertService
            .RevertMergedChapterAsync(mergedRow, ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(2, restored.Count);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        AssertCbzPages(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [("base1.png", base1), ("base2.png", base2)]
        );
        Assert.Equal(baseComic, ReadCbzComicInfo(Path.Combine(seriesDir, "Chapter 20.cbz")));
        AssertCbzPages(Path.Combine(seriesDir, "Chapter 20.2.cbz"), [("part1.jpg", part1)]);
        Assert.Equal(partComic, ReadCbzComicInfo(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(mergedPath));
        Assert.False(ChapterArchiveWriteGate.IsTracked(mergedPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id)
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        Assert.Equal(
            ["Chapter 20.2.cbz", "Chapter 20.cbz", "Chapter 21.cbz"],
            rows.Select(r => r.FileName)
        );
        Assert.Equal(Path.Combine("Test Manga", "Chapter 20.2.cbz"), rows[0].RelativePath);
        Assert.Equal(Path.Combine("Test Manga", "Chapter 20.cbz"), rows[1].RelativePath);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledBaseInPlaceMerge_ThenRevert_RestoresBothNormalAndUpscaledPartsAtMergedPaths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        UpscalerProfile profile;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(
                NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 20.2.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null)
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string baseComic =
            "<ComicInfo><Series>Test Manga</Series><Number>20</Number><Writer>Base Author</Writer></ComicInfo>";
        string partComic =
            "<ComicInfo><Series>Test Manga</Series><Number>20.2</Number><Writer>Part Author</Writer></ComicInfo>";
        byte[] normalBase1 = Encoding.UTF8.GetBytes("normal-base-1");
        byte[] normalBase2 = Encoding.UTF8.GetBytes("normal-base-2");
        byte[] normalPart = Encoding.UTF8.GetBytes("normal-part-1");
        byte[] upscaledBase1 = Encoding.UTF8.GetBytes("upscaled-base-1");
        byte[] upscaledBase2 = Encoding.UTF8.GetBytes("upscaled-base-2");
        byte[] upscaledPart = Encoding.UTF8.GetBytes("upscaled-part-1");
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [("base1.png", normalBase1), ("base2.png", normalBase2)],
            baseComic
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.2.cbz"),
            [("part1.png", normalPart)],
            partComic
        );
        CreateCbz(
            Path.Combine(upscaledSeriesDir, "Chapter 20.cbz"),
            [("base1.png", upscaledBase1), ("base2.png", upscaledBase2)],
            baseComic
        );
        CreateCbz(
            Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz"),
            [("part1.png", upscaledPart)],
            partComic
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string mergedNormalPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string mergedUpscaledPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        Assert.True(File.Exists(mergedNormalPath));
        Assert.True(File.Exists(mergedUpscaledPath));
        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz", ct);
        Assert.True(mergedRow.IsUpscaled);
        MergedChapterInfo info = await db.MergedChapterInfos.SingleAsync(
            m => m.ChapterId == mergedRow.Id,
            ct
        );
        Assert.Equal(["20", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));

        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            Substitute.For<ITaskQueue>(),
            new UpscalerJsonHandlingService(
                NullLogger<UpscalerJsonHandlingService>.Instance,
                new GenericFileSystem()
            )
        );

        List<Chapter> restored = await revertService
            .RevertMergedChapterAsync(mergedRow, ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(2, restored.Count);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        foreach (string directory in new[] { seriesDir, upscaledSeriesDir })
        {
            Assert.DoesNotContain(Directory.GetFiles(directory), path =>
                path.EndsWith(".tmp", StringComparison.Ordinal)
                || Path.GetFileName(path)
                    .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
            );
        }

        AssertCbzPages(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [("base1.png", normalBase1), ("base2.png", normalBase2)]
        );
        AssertCbzPages(Path.Combine(seriesDir, "Chapter 20.2.cbz"), [("part1.png", normalPart)]);
        AssertCbzPages(
            Path.Combine(upscaledSeriesDir, "Chapter 20.cbz"),
            [("base1.png", upscaledBase1), ("base2.png", upscaledBase2)]
        );
        AssertCbzPages(
            Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz"),
            [("part1.png", upscaledPart)]
        );
        AssertCbzHasUpscalerJson(Path.Combine(upscaledSeriesDir, "Chapter 20.cbz"));
        AssertCbzHasUpscalerJson(Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz"));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_upscaledRoot));
        Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(mergedNormalPath));
        Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(mergedUpscaledPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id && c.FileName != "Chapter 21.cbz")
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        Assert.Equal(["Chapter 20.2.cbz", "Chapter 20.cbz"], rows.Select(r => r.FileName));
        Assert.All(rows, row =>
        {
            Assert.True(row.IsUpscaled);
            Assert.Equal(profile.Id, row.UpscalerProfileId);
        });
        Assert.Equal(Path.Combine("Test Manga", "Chapter 20.2.cbz"), rows[0].RelativePath);
        Assert.Equal(Path.Combine("Test Manga", "Chapter 20.cbz"), rows[1].RelativePath);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertBaseInPlace_WhenSaveFails_RestoresMergedArchiveAndRemovesRestoredParts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string comic = "<ComicInfo><Series>Test Manga</Series><Number>20</Number></ComicInfo>";
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [("base1.png", "base-page-1"u8.ToArray()), ("base2.png", "base-page-2"u8.ToArray())],
            comic
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.2.cbz"),
            [("part1.png", "part-page-1"u8.ToArray())],
            comic
        );

        Chapter mergedRow;
        await using (ApplicationDbContext mergeDb = await _database.CreateContextAsync(ct))
        {
            ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(mergeDb);
            Manga loaded = await mergeDb
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
            mergedRow = await mergeDb
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz", ct);
        }

        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        await using (var failingContext = new ThrowingSaveContext(_database.CreateOptions()))
        {
            Chapter loadedChapter = await failingContext
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .SingleAsync(c => c.Id == mergedRow.Id, ct);
            ChapterMergeRevertService failingService = CreateRevertService(
                failingContext,
                new MetadataHandlingService(
                    NullLogger<MetadataHandlingService>.Instance,
                    new GenericFileSystem()
                ),
                Substitute.For<ITaskQueue>()
            );

            await Assert.ThrowsAsync<IOException>(() =>
                failingService.RevertMergedChapterAsync(loadedChapter, ct)
            );
        }

        Assert.True(File.Exists(mergedPath));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(mergedPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(
            await verify.Chapters.AnyAsync(
                c => c.Id == mergedRow.Id && c.FileName == "Chapter 20.cbz",
                ct
            )
        );
        Assert.False(await verify.Chapters.AnyAsync(c => c.FileName == "Chapter 20.2.cbz", ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == mergedRow.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Revert_RestoreFailureOnSecondPart_RemovesFirstRestoredPartAndRetrySucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.1.cbz"),
            [("a.png", "A"u8.ToArray())],
            comicInfoXml: null
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.2.cbz"),
            [("b.png", "B"u8.ToArray())],
            comicInfoXml: null
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.FileName == "Chapter 20.cbz", ct);

        var failingMetadata = new FailOnNthZipWriteMetadataService(
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            failOnCall: 2
        );
        ChapterMergeRevertService failingService = CreateRevertService(
            db,
            failingMetadata,
            Substitute.For<ITaskQueue>()
        );

        await Assert.ThrowsAsync<IOException>(() =>
            failingService.RevertMergedChapterAsync(mergedRow, ct)
        );

        Assert.True(File.Exists(mergedPath));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );

        await using ApplicationDbContext verifyFailed = await _database.CreateContextAsync(ct);
        Assert.True(await verifyFailed.Chapters.AnyAsync(c => c.Id == mergedRow.Id, ct));
        Assert.True(
            await verifyFailed.MergedChapterInfos.AnyAsync(m => m.ChapterId == mergedRow.Id, ct)
        );
        Assert.Equal(2, await verifyFailed.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));

        await using ApplicationDbContext retryDb = await _database.CreateContextAsync(ct);
        Chapter retryRow = await retryDb
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == mergedRow.Id, ct);
        ChapterMergeRevertService retryService = CreateRevertService(
            retryDb,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            Substitute.For<ITaskQueue>()
        );

        List<Chapter> restored = await retryService.RevertMergedChapterAsync(retryRow, ct);

        Assert.Equal(2, restored.Count);
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.False(File.Exists(mergedPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Revert_PostCommitTaskSchedulingFailure_LeavesDbCommittedJournalWhoseRecoveryFinishesWithoutRestoringRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        UpscalerProfile profile;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, profile) = await SeedUpscaledAsync(
                setup,
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.1.cbz"),
            [("a.png", "A"u8.ToArray())],
            comicInfoXml: "<ComicInfo><Number>20.1</Number></ComicInfo>"
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.2.cbz"),
            [("b.png", "B"u8.ToArray())],
            comicInfoXml: "<ComicInfo><Number>20.2</Number></ComicInfo>"
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        // The merge produced a not-upscaled merged row (parts had no upscaled siblings); mark it
        // upscaled with a profile while leaving the merged upscaled archive absent so revert must
        // schedule per-part upscale tasks after the database commit.
        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.FileName == "Chapter 20.cbz", ct);
        UpscalerProfile trackedProfile = await db.UpscalerProfiles.SingleAsync(
            p => p.Id == profile.Id,
            ct
        );
        mergedRow.IsUpscaled = true;
        mergedRow.UpscalerProfileId = trackedProfile.Id;
        mergedRow.UpscalerProfile = trackedProfile;
        await db.SaveChangesAsync(ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        Assert.True(File.Exists(mergedPath));
        var taskQueue = Substitute.For<ITaskQueue>();
        taskQueue
            .When(q => q.EnqueueAsync(Arg.Any<UpscaleTask>()))
            .Do(_ => throw new InvalidOperationException("queue failure"));
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            taskQueue,
            scheduler: CreateFailingScheduler("queue failure")
        );

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                revertService.RevertMergedChapterAsync(mergedRow, ct)
        );
        Assert.Equal("queue failure", failure.Message);

        IReadOnlyList<string> journals = ChapterMergeJournal.EnumerateJournalFiles(
            _notUpscaledRoot
        );
        string journal = Assert.Single(journals);
        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journal, ct);
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
        Assert.Equal(ChapterMergeJournalKind.Revert, read.Record!.Kind);

        await using ApplicationDbContext afterFailure = await _database.CreateContextAsync(ct);
        Assert.False(await afterFailure.Chapters.AnyAsync(c => c.Id == mergedRow.Id, ct));
        Assert.True(
            await afterFailure.Chapters.AnyAsync(c => c.FileName == "Chapter 20.1.cbz", ct)
        );
        Assert.True(
            await afterFailure.Chapters.AnyAsync(c => c.FileName == "Chapter 20.2.cbz", ct)
        );

        ChapterMergePendingRecoverySummary pending =
            await ChapterMergePendingRecovery.RecoverRootsAsync(
                [_notUpscaledRoot, _upscaledRoot],
                (record, token) =>
                    ChapterMergePendingRecovery.GetDbCommitStateAsync(afterFailure, record, token),
                heldBatch: null,
                logger: NullLogger.Instance,
                cancellationToken: ct
            );

        // The required missing-part upscale tasks were not scheduled: recovery must not silently
        // finalize the committed journal without a handler that can perform them.
        Assert.True(pending.NeedsAttention);
        Assert.Single(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));

        var scheduledMissingParts = new List<string>();
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverRootsAsync(
                [_notUpscaledRoot, _upscaledRoot],
                (record, token) =>
                    ChapterMergePendingRecovery.GetDbCommitStateAsync(afterFailure, record, token),
                heldBatch: null,
                logger: NullLogger.Instance,
                cancellationToken: ct,
                postCommitHandler: (request, _) =>
                {
                    scheduledMissingParts.AddRange(
                        request.Record.PostCommit?.MissingUpscalePartFileNames ?? []
                    );
                    return Task.CompletedTask;
                }
            );

        Assert.True(summary.Changed);
        Assert.False(summary.NeedsAttention);
        Assert.Equal(["Chapter 20.1.cbz", "Chapter 20.2.cbz"], scheduledMissingParts.Order());
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.False(File.Exists(mergedPath));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == mergedRow.Id, ct));
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledExtendMerge_ThenRevert_RestoresNormalAndUpscaledPartsAndDeletesBothMergedArchives()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        UpscalerProfile profile;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(
                NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 20.3.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null)
            );
            await setup.SaveChangesAsync(ct);
            Chapter seededMergedRow = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
                ct
            );
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = seededMergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["p1.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            OriginalComicInfoXml = "<ComicInfo><Number>20.1</Number></ComicInfo>",
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["p2.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                            OriginalComicInfoXml = "<ComicInfo><Number>20.2</Number></ComicInfo>",
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [("0000.png", "n1"u8.ToArray()), ("0001.png", "n2"u8.ToArray())],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.3.cbz"),
            [("p3.png", "n3"u8.ToArray())],
            "<ComicInfo><Number>20.3</Number></ComicInfo>"
        );
        CreateCbz(
            Path.Combine(upscaledSeriesDir, "Chapter 20.cbz"),
            [("0000.png", "u1"u8.ToArray()), ("0001.png", "u2"u8.ToArray())],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz"),
            [("p3.png", "u3"u8.ToArray())],
            "<ComicInfo><Number>20.3</Number></ComicInfo>"
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string mergedNormal = Path.Combine(seriesDir, "Chapter 20.cbz");
        string mergedUpscaled = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        Assert.True(File.Exists(mergedNormal));
        Assert.True(File.Exists(mergedUpscaled));
        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.FileName == "Chapter 20.cbz", ct);
        Assert.True(mergedRow.IsUpscaled);

        var upscalerJson = new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );
        var taskQueue = Substitute.For<ITaskQueue>();
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            taskQueue,
            upscalerJson
        );

        List<Chapter> restored = await revertService.RevertMergedChapterAsync(mergedRow, ct);

        Assert.Equal(3, restored.Count);
        Assert.False(File.Exists(mergedNormal));
        Assert.False(File.Exists(mergedUpscaled));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertCbzContains(
            Path.Combine(seriesDir, "Chapter 20.1.cbz"),
            [("p1.png", "n1"u8.ToArray())]
        );
        AssertCbzContains(
            Path.Combine(seriesDir, "Chapter 20.2.cbz"),
            [("p2.png", "n2"u8.ToArray())]
        );
        AssertCbzContains(
            Path.Combine(seriesDir, "Chapter 20.3.cbz"),
            [("p3.png", "n3"u8.ToArray())]
        );
        AssertCbzContains(
            Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz"),
            [("p1.png", "u1"u8.ToArray())]
        );
        AssertCbzContains(
            Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz"),
            [("p2.png", "u2"u8.ToArray())]
        );
        AssertCbzContains(
            Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz"),
            [("p3.png", "u3"u8.ToArray())]
        );
        AssertCbzHasUpscalerJson(Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz"));
        AssertCbzHasUpscalerJson(Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz"));
        AssertCbzHasUpscalerJson(Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz"));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id && c.FileName != "Chapter 21.cbz")
            .ToListAsync(ct);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.True(row.IsUpscaled);
            Assert.Equal(profile.Id, row.UpscalerProfileId);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledRevert_WhenUpscaledRestoreFailsMidway_LeavesBothMergedArchivesAndRetries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        UpscalerProfile profile;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(
                NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 20.3.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null)
            );
            await setup.SaveChangesAsync(ct);
            Chapter seededMergedRow = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
                ct
            );
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = seededMergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["p1.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["p2.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [("0000.png", "n1"u8.ToArray()), ("0001.png", "n2"u8.ToArray())],
            null
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.3.cbz"),
            [("p3.png", "n3"u8.ToArray())],
            null
        );
        CreateCbz(
            Path.Combine(upscaledSeriesDir, "Chapter 20.cbz"),
            [("0000.png", "u1"u8.ToArray()), ("0001.png", "u2"u8.ToArray())],
            null
        );
        CreateCbz(
            Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz"),
            [("p3.png", "u3"u8.ToArray())],
            null
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string mergedNormal = Path.Combine(seriesDir, "Chapter 20.cbz");
        string mergedUpscaled = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        byte[] normalBefore = await File.ReadAllBytesAsync(mergedNormal, ct);
        byte[] upscaledBefore = await File.ReadAllBytesAsync(mergedUpscaled, ct);
        Chapter mergedRow = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.FileName == "Chapter 20.cbz", ct);

        // Three normal parts are restored first (calls 1-3); the upscaled restore publishes its
        // first part on call 4 and fails on its second part (call 5).
        var failingMetadata = new FailOnNthZipWriteMetadataService(
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            failOnCall: 5
        );
        ChapterMergeRevertService failingService = CreateRevertService(
            db,
            failingMetadata,
            Substitute.For<ITaskQueue>(),
            Substitute.For<IUpscalerJsonHandlingService>()
        );

        await Assert.ThrowsAsync<IOException>(() =>
            failingService.RevertMergedChapterAsync(mergedRow, ct)
        );

        Assert.True(File.Exists(mergedNormal));
        Assert.Equal(normalBefore, await File.ReadAllBytesAsync(mergedNormal, ct));
        Assert.True(File.Exists(mergedUpscaled));
        Assert.Equal(upscaledBefore, await File.ReadAllBytesAsync(mergedUpscaled, ct));
        foreach (string part in new[] { "20.1", "20.2", "20.3" })
        {
            Assert.False(File.Exists(Path.Combine(seriesDir, $"Chapter {part}.cbz")));
            Assert.False(File.Exists(Path.Combine(upscaledSeriesDir, $"Chapter {part}.cbz")));
        }
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));

        await using ApplicationDbContext verifyFailed = await _database.CreateContextAsync(ct);
        Assert.True(await verifyFailed.Chapters.AnyAsync(c => c.Id == mergedRow.Id, ct));
        Assert.True(
            await verifyFailed.MergedChapterInfos.AnyAsync(m => m.ChapterId == mergedRow.Id, ct)
        );

        await using ApplicationDbContext retryDb = await _database.CreateContextAsync(ct);
        Chapter retryRow = await retryDb
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.Id == mergedRow.Id, ct);
        var upscalerJson = Substitute.For<IUpscalerJsonHandlingService>();
        ChapterMergeRevertService retryService = CreateRevertService(
            retryDb,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            Substitute.For<ITaskQueue>(),
            upscalerJson
        );

        List<Chapter> restored = await retryService.RevertMergedChapterAsync(retryRow, ct);

        Assert.Equal(3, restored.Count);
        Assert.False(File.Exists(mergedNormal));
        Assert.False(File.Exists(mergedUpscaled));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.3.cbz")));
        Assert.True(File.Exists(Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz")));
        Assert.True(File.Exists(Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledRevert_MetadataWriteSucceedsThenFailsBeforeJournalHashUpdate_FailsClosedWithoutCorruption()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        Chapter mergedRow;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            mergedRow = NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile);
            setup.Chapters.Add(mergedRow);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = mergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0000.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string upscaledMergedPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            [("0000.png", "n1"u8.ToArray()), ("0001.png", "n2"u8.ToArray())],
            null
        );
        CreateCbz(
            upscaledMergedPath,
            [("0000.png", "u1"u8.ToArray()), ("0001.png", "u2"u8.ToArray())],
            null
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        byte[] upscaledMergedBefore = await File.ReadAllBytesAsync(upscaledMergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.Id == mergedRow.Id, ct);
        IUpscalerJsonHandlingService realUpscalerJson = new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            Substitute.For<ITaskQueue>(),
            new MutateThenThrowUpscalerJsonHandlingService(realUpscalerJson)
        );

        await Assert.ThrowsAsync<IOException>(() =>
            revertService.RevertMergedChapterAsync(loaded, ct)
        );

        // The metadata write changed the first restored upscaled archive before the journal hash
        // update, then threw. Every restored part stays readable and uncorrupted, the unmodified
        // part still matches its journal hash, and the mutated part's recorded hash no longer
        // matches its bytes.
        string restoredNormal1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restoredNormal2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string restoredUpscaled1 = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string restoredUpscaled2 = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        AssertCbzContains(restoredNormal1, [("0000.png", "n1"u8.ToArray())]);
        AssertCbzContains(restoredNormal2, [("0001.png", "n2"u8.ToArray())]);
        AssertCbzContains(restoredUpscaled1, [("0000.png", "u1"u8.ToArray())]);
        AssertCbzContains(restoredUpscaled2, [("0001.png", "u2"u8.ToArray())]);
        AssertCbzHasUpscalerJson(restoredUpscaled1);
        using (ZipArchive untouchedUpscaled = ZipFile.OpenRead(restoredUpscaled2))
        {
            Assert.Null(untouchedUpscaled.GetEntry("upscaler.json"));
        }

        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Equal(upscaledMergedBefore, await File.ReadAllBytesAsync(upscaledMergedPath, ct));
        string journalPath = Assert.Single(
            ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot)
        );
        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journalPath, ct);
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
        Assert.NotNull(read.Record);
        ChapterMergeJournalRevertFiles revert = Assert.IsType<ChapterMergeJournalRevertFiles>(
            read.Record!.Revert
        );
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        ChapterMergeJournalConsumedFile mutatedEntry = revert.RestoredUpscaledParts.Single(entry =>
            string.Equals(entry.FullPath, restoredUpscaled1, pathComparison)
        );
        ChapterMergeJournalConsumedFile untouchedEntry = revert.RestoredUpscaledParts.Single(
            entry => string.Equals(entry.FullPath, restoredUpscaled2, pathComparison)
        );
        string mutatedActualHash = await ContentHash.ComputeSha256HexAsync(restoredUpscaled1, ct);
        Assert.False(ContentHash.Matches(mutatedEntry.ContentHash, mutatedActualHash));
        Assert.True(
            ContentHash.Matches(
                untouchedEntry.ContentHash,
                await ContentHash.ComputeSha256HexAsync(restoredUpscaled2, ct)
            )
        );

        byte[] restoredNormal1Bytes = await File.ReadAllBytesAsync(restoredNormal1, ct);
        byte[] restoredNormal2Bytes = await File.ReadAllBytesAsync(restoredNormal2, ct);
        byte[] restoredUpscaled1Bytes = await File.ReadAllBytesAsync(restoredUpscaled1, ct);
        byte[] restoredUpscaled2Bytes = await File.ReadAllBytesAsync(restoredUpscaled2, ct);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterMergeDbCommitState witness = await ChapterMergePendingRecovery.GetDbCommitStateAsync(
            verify,
            read.Record,
            ct
        );
        Assert.Equal(ChapterMergeDbCommitState.NotCommitted, witness);
        ChapterMergeRecoveryMutationGuard recoveryGuard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                verify,
                loaded.Manga.Library,
                heldBatch: null,
                NullLogger.Instance
            );
        ChapterMergeRecoveryResult recovery = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(witness),
            heldBatch: null,
            NullLogger.Instance,
            ct,
            mutationGuard: recoveryGuard
        );
        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, recovery.Outcome);
        Assert.False(recovery.DbCommitted);
        Assert.Contains(
            $"restored part '{restoredUpscaled1}'",
            recovery.Reason ?? string.Empty,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "changed since this attempt published it",
            recovery.Reason ?? string.Empty,
            StringComparison.Ordinal
        );

        // Recovery refused to silently roll back or roll forward over the mismatched files.
        Assert.True(File.Exists(journalPath));
        Assert.Equal(
            ChapterMergeJournalReadStatus.Valid,
            (await ChapterMergeJournal.ReadAsync(journalPath, ct)).Status
        );
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Equal(upscaledMergedBefore, await File.ReadAllBytesAsync(upscaledMergedPath, ct));
        Assert.Equal(restoredNormal1Bytes, await File.ReadAllBytesAsync(restoredNormal1, ct));
        Assert.Equal(restoredNormal2Bytes, await File.ReadAllBytesAsync(restoredNormal2, ct));
        Assert.Equal(restoredUpscaled1Bytes, await File.ReadAllBytesAsync(restoredUpscaled1, ct));
        Assert.Equal(restoredUpscaled2Bytes, await File.ReadAllBytesAsync(restoredUpscaled2, ct));
        Assert.True(await verify.Chapters.AnyAsync(c => c.Id == mergedRow.Id, ct));
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledRevert_PostCommitMissingPartFailure_LeavesProducerJournalFinalHashAndForwardRecoveryRollsForward()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        UpscalerProfile profile;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            Chapter mergedRow = NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile);
            setup.Chapters.Add(mergedRow);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = mergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0000.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            OriginalComicInfoXml = "<ComicInfo><Number>20.1</Number></ComicInfo>",
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                            OriginalComicInfoXml = "<ComicInfo><Number>20.2</Number></ComicInfo>",
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string upscaledMergedPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string restoredUpscaledPath = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        CreateCbz(
            mergedPath,
            [("0000.png", "n1"u8.ToArray()), ("0001.png", "n2"u8.ToArray())],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        // Only the first part is available in the upscaled merged archive; the second part must be
        // scheduled for individual upscaling after commit.
        CreateCbz(
            upscaledMergedPath,
            [("0000.png", "u1"u8.ToArray())],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.FileName == "Chapter 20.cbz", ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        taskQueue
            .When(q => q.EnqueueAsync(Arg.Any<UpscaleTask>()))
            .Do(_ => throw new InvalidOperationException("queue failure"));
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            taskQueue,
            new UpscalerJsonHandlingService(
                NullLogger<UpscalerJsonHandlingService>.Instance,
                new GenericFileSystem()
            ),
            scheduler: CreateFailingScheduler("queue failure")
        );

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                revertService.RevertMergedChapterAsync(loaded, ct)
        );
        Assert.Equal("queue failure", failure.Message);

        string journalPath = Assert.Single(
            ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot)
        );
        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journalPath, ct);
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
        ChapterMergeJournalRecord record = read.Record!;
        Assert.Equal(ChapterMergeJournalKind.Revert, record.Kind);
        ChapterMergeJournalConsumedFile restoredUpscaled = Assert.Single(
            record.Revert!.RestoredUpscaledParts
        );
        Assert.Equal(upscaledSeriesDir, Path.GetDirectoryName(restoredUpscaled.FullPath));
        string finalUpscaledHash = await ContentHash.ComputeSha256HexAsync(
            restoredUpscaledPath,
            ct
        );
        Assert.Equal(finalUpscaledHash, restoredUpscaled.ContentHash);
        Assert.Equal(["Chapter 20.2.cbz"], record.PostCommit!.MissingUpscalePartFileNames);
        AssertCbzHasUpscalerJson(restoredUpscaledPath);

        var recoveredMissingParts = new List<string>();
        await using ApplicationDbContext recoveryDb = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                recoveryDb,
                library,
                NullLogger.Instance,
                ct,
                postCommitHandler: (request, _) =>
                {
                    recoveredMissingParts.AddRange(
                        request.Record.PostCommit?.MissingUpscalePartFileNames ?? []
                    );
                    return Task.CompletedTask;
                }
            );

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(summary.Changed);
        ChapterMergeRecoveryResult recovery = Assert.Single(summary.Results);
        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, recovery.Outcome);
        Assert.True(recovery.DbCommitted);
        Assert.Equal(["Chapter 20.2.cbz"], recoveredMissingParts);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(mergedPath));
        Assert.True(File.Exists(upscaledMergedPath));
        Assert.True(File.Exists(restoredUpscaledPath));
        Assert.Equal(
            finalUpscaledHash,
            await ContentHash.ComputeSha256HexAsync(restoredUpscaledPath, ct)
        );
        AssertCbzHasUpscalerJson(restoredUpscaledPath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Revert_WhenLibraryRootIsVolumeRoot_RefusesBeforeAnyWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string volumeRoot = Path.GetPathRoot(_root)!;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Volume Root Library",
                NotUpscaledLibraryPath = volumeRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            Substitute.For<ITaskQueue>()
        );

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            revertService.RevertMergedChapterAsync(chapter, ct)
        );
        Assert.Contains("filesystem/volume root", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static void CreateCbz(
        string path,
        IReadOnlyList<(string Name, byte[] Bytes)> pages,
        string? comicInfoXml
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        if (!string.IsNullOrEmpty(comicInfoXml))
        {
            ZipArchiveEntry comicEntry = archive.CreateEntry("ComicInfo.xml");
            using Stream comicStream = comicEntry.Open();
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

    private static void AssertCbzPages(
        string path,
        IReadOnlyList<(string Name, byte[] Bytes)> expectedPages
    )
    {
        List<(string Name, byte[] Bytes)> actual = ReadCbzEntries(path);
        Assert.Equal(expectedPages.Select(p => p.Name), actual.Select(p => p.Name));
        for (int i = 0; i < expectedPages.Count; i++)
        {
            Assert.Equal(expectedPages[i].Bytes, actual[i].Bytes);
        }
    }

    private static List<(string Name, byte[] Bytes)> ReadCbzEntries(string path)
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        return archive
            .Entries.Where(e =>
                !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
            )
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .Select(e =>
            {
                using Stream stream = e.Open();
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                return (e.Name, MergeTestPageFixtures.ReadPayload(memory.ToArray()));
            })
            .ToList();
    }

    private static string? ReadCbzComicInfo(string path)
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        ZipArchiveEntry? comic = archive.GetEntry("ComicInfo.xml");
        if (comic is null)
        {
            return null;
        }

        using Stream stream = comic.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void AssertCbz(
        string path,
        IReadOnlyList<(string Name, byte[] Bytes)> expectedPages,
        string? expectedComicInfoXml
    )
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        List<(string Name, byte[] Bytes)> pages = archive
            .Entries.Where(e =>
                !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
            )
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .Select(e =>
            {
                using Stream stream = e.Open();
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                return (e.Name, MergeTestPageFixtures.ReadPayload(memory.ToArray()));
            })
            .ToList();
        Assert.Equal(expectedPages.Select(p => p.Name), pages.Select(p => p.Name));
        for (int i = 0; i < expectedPages.Count; i++)
        {
            Assert.Equal(expectedPages[i].Bytes, pages[i].Bytes);
        }
        if (expectedComicInfoXml is not null)
        {
            ZipArchiveEntry comic = archive.GetEntry("ComicInfo.xml")!;
            using Stream stream = comic.Open();
            using var reader = new StreamReader(stream);
            Assert.Equal(expectedComicInfoXml, reader.ReadToEnd());
        }
    }

    private static void AssertCbzContains(
        string path,
        IReadOnlyList<(string Name, byte[] Bytes)> expectedPages
    )
    {
        Assert.True(File.Exists(path), $"Expected restored part '{path}' to exist.");
        using ZipArchive archive = ZipFile.OpenRead(path);
        foreach ((string name, byte[] bytes) in expectedPages)
        {
            ZipArchiveEntry entry = archive.GetEntry(name)!;
            Assert.NotNull(entry);
            using Stream stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            Assert.Equal(bytes, MergeTestPageFixtures.ReadPayload(memory.ToArray()));
        }
    }

    private static void AssertCbzHasUpscalerJson(string path)
    {
        Assert.True(File.Exists(path), $"Expected upscaled part '{path}' to exist.");
        using ZipArchive archive = ZipFile.OpenRead(path);
        ZipArchiveEntry? entry = archive.GetEntry("upscaler.json");
        Assert.NotNull(entry);
        using Stream stream = entry!.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string json = reader.ReadToEnd();
        Assert.Contains("Profile", json, StringComparison.Ordinal);
    }

    private static Chapter NewChapter(
        string fileName,
        Manga manga,
        bool isUpscaled,
        UpscalerProfile? profile
    ) =>
        new()
        {
            FileName = fileName,
            RelativePath = Path.Combine("Test Manga", fileName),
            Manga = manga,
            IsUpscaled = isUpscaled,
            UpscalerProfile = profile,
        };

    private async Task<(Library Library, Manga Manga, List<Chapter> Chapters)> SeedAsync(
        ApplicationDbContext context,
        string title,
        string[] fileNames,
        CancellationToken ct
    )
    {
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = null,
            MergeChapterParts = true,
        };
        var manga = new Manga
        {
            PrimaryTitle = title,
            Library = library,
            MergeChapterParts = true,
        };
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        var chapters = new List<Chapter>();
        foreach (string fileName in fileNames)
        {
            var chapter = new Chapter
            {
                FileName = fileName,
                RelativePath = Path.Combine(title, fileName),
                Manga = manga,
            };
            chapters.Add(chapter);
            context.Chapters.Add(chapter);
        }

        await context.SaveChangesAsync(ct);
        return (library, manga, chapters);
    }

    private async Task<(Library Library, Manga Manga, UpscalerProfile Profile)> SeedUpscaledAsync(
        ApplicationDbContext context,
        string[] fileNames,
        CancellationToken ct
    )
    {
        var profile = new UpscalerProfile
        {
            Name = "Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 80,
        };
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
        var chapters = new List<Chapter>();
        foreach (string fileName in fileNames)
        {
            var chapter = new Chapter
            {
                FileName = fileName,
                RelativePath = Path.Combine("Test Manga", fileName),
                Manga = manga,
            };
            chapters.Add(chapter);
            context.Chapters.Add(chapter);
        }

        await context.SaveChangesAsync(ct);
        return (library, manga, profile);
    }

    private async Task<ChapterMergeCoordinator> CreateCoordinatorAsync(ApplicationDbContext db)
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
        await Task.CompletedTask;
        return new ChapterMergeCoordinator(
            db,
            merger,
            upscale,
            Substitute.For<ITaskQueue>(),
            metadata,
            PublishingFileSystem.Create(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            NullLogger<ChapterMergeCoordinator>.Instance,
            TestSchedulerFactory.CreateSubstitute()
        );
    }

    private static ChapterMergeRevertService CreateRevertService(
        ApplicationDbContext db,
        IMetadataHandlingService metadata,
        ITaskQueue taskQueue,
        IUpscalerJsonHandlingService? upscalerJson = null,
        UnifiedTaskScheduler? scheduler = null
    )
    {
        var partMerger = new ChapterPartMerger(
            metadata,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );
        return new ChapterMergeRevertService(
            db,
            partMerger,
            Substitute.For<IChapterChangedNotifier>(),
            upscalerJson ?? Substitute.For<IUpscalerJsonHandlingService>(),
            taskQueue,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            NullLogger<ChapterMergeRevertService>.Instance,
            scheduler ?? TestSchedulerFactory.CreateSubstitute()
        );
    }

    private static UnifiedTaskScheduler CreateFailingScheduler(string message)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ => throw new InvalidOperationException(message));
        return TestSchedulerFactory.Create(scopeFactory);
    }

    private sealed class ThrowingSaveContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new IOException("simulated save failure");
    }

    private sealed class MutateThenThrowUpscalerJsonHandlingService(
        IUpscalerJsonHandlingService inner
    ) : IUpscalerJsonHandlingService
    {
        public Task<UpscalerProfileJsonDto?> ReadUpscalerJsonAsync(
            string cbzFilePath,
            CancellationToken cancellationToken
        ) => inner.ReadUpscalerJsonAsync(cbzFilePath, cancellationToken);

        public Task<UpscalerMarkerReadResult> ReadUpscalerMarkerAsync(
            string cbzFilePath,
            CancellationToken cancellationToken
        ) => inner.ReadUpscalerMarkerAsync(cbzFilePath, cancellationToken);

        public Task WriteUpscalerJsonToStagingFileAsync(
            string stagingFilePath,
            UpscalerProfile profile,
            CancellationToken cancellationToken
        ) => inner.WriteUpscalerJsonToStagingFileAsync(stagingFilePath, profile, cancellationToken);

        public Task WriteUpscalerJsonToStagingFileAsync(
            string stagingFilePath,
            UpscalerProfile profile,
            IReadOnlyList<PageUpscaleMetadata> pages,
            CancellationToken cancellationToken
        ) =>
            inner.WriteUpscalerJsonToStagingFileAsync(
                stagingFilePath,
                profile,
                pages,
                cancellationToken
            );

        public Task WriteUpscalerJsonAsync(
            ZipArchive archive,
            UpscalerProfile profile,
            CancellationToken cancellationToken
        ) => inner.WriteUpscalerJsonAsync(archive, profile, cancellationToken);

        public Task WriteUpscalerJsonAsync(
            ZipArchive archive,
            UpscalerProfile profile,
            IReadOnlyList<PageUpscaleMetadata> pages,
            CancellationToken cancellationToken
        ) => inner.WriteUpscalerJsonAsync(archive, profile, pages, cancellationToken);

        public async Task WriteUpscalerJsonToChapterAsync(
            string cbzFilePath,
            UpscalerProfile profile,
            CancellationToken cancellationToken
        )
        {
            await inner.WriteUpscalerJsonToChapterAsync(cbzFilePath, profile, cancellationToken);
            throw new IOException("simulated crash after metadata write");
        }

        public async Task WriteUpscalerJsonToChapterAsync(
            string cbzFilePath,
            UpscalerProfile profile,
            IReadOnlyList<PageUpscaleMetadata> pages,
            CancellationToken cancellationToken
        )
        {
            await inner.WriteUpscalerJsonToChapterAsync(
                cbzFilePath,
                profile,
                pages,
                cancellationToken
            );
            throw new IOException("simulated crash after metadata write");
        }
    }

    private sealed class FailOnNthZipWriteMetadataService(
        IMetadataHandlingService inner,
        int failOnCall
    ) : IMetadataHandlingService
    {
        private int _zipWriteCalls;

        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            inner.GetSeriesAndTitleFromComicInfoAsync(file);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            inner.ReadComicInfoAsync(file);

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(file, metadata);

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata)
        {
            _zipWriteCalls++;
            if (_zipWriteCalls == failOnCall)
            {
                return Task.FromException(new IOException("injected restore metadata failure"));
            }

            return inner.WriteComicInfoAsync(archive, metadata);
        }

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);
    }
}
