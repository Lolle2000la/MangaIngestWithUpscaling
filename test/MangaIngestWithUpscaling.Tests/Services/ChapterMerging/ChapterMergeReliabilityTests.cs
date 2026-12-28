using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

[Collection(JournalCacheTestCollection.Name)]
public class ChapterMergeReliabilityTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public ChapterMergeReliabilityTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("merge-reliability-").FullName;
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
    public async Task ProcessExistingChapterParts_RetroactiveThreePartMerge_PublishesCompleteArchiveAndDeletesParts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        List<Chapter> parts;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, parts) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 29.1.cbz", "Chapter 29.2.cbz", "Chapter 29.3.cbz", "Chapter 30.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 29.1.cbz"), "01.jpg", "02.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 29.2.cbz"), "01.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 29.3.cbz"), "01.jpg", "02.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 30.cbz"), "01.jpg");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 29.cbz");
        Assert.True(File.Exists(mergedPath));
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0000.jpg", "0001.jpg", "0002.jpg", "0003.jpg", "0004.jpg"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        foreach (string part in new[] { "29.1", "29.2", "29.3" })
        {
            Assert.False(File.Exists(Path.Combine(seriesDir, $"Chapter {part}.cbz")));
        }

        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id)
            .ToListAsync(ct);
        Chapter mergedRow = Assert.Single(rows, row => row.FileName == "Chapter 29.cbz");
        Assert.Equal(Path.Combine("Test Manga", "Chapter 29.cbz"), mergedRow.RelativePath);
        Assert.Equal(2, rows.Count);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.ChapterId == mergedRow.Id, ct);
        Assert.Equal("29", info.MergedChapterNumber);
        Assert.Equal(3, info.OriginalParts.Count);
        Assert.Equal(["29.1", "29.2", "29.3"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            [(0, 1), (2, 2), (3, 4)],
            info.OriginalParts.Select(p => (p.StartPageIndex, p.EndPageIndex))
        );
        Assert.Equal(["01.jpg", "02.jpg"], info.OriginalParts[0].PageNames);
        Assert.All(info.OriginalParts, part =>
        {
            Assert.False(string.IsNullOrWhiteSpace(part.OperationId));
            Assert.False(string.IsNullOrWhiteSpace(part.ContentHash));
            Assert.False(string.IsNullOrWhiteSpace(part.OriginalRelativePath));
            Assert.NotNull(part.OriginalChapterId);
        });
        Assert.Single(info.OriginalParts.Select(p => p.OperationId).Distinct());

        // A second run is a no-op: archive bytes and rows remain unchanged.
        byte[] bytesBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        await using ApplicationDbContext second = await _database.CreateContextAsync(ct);
        Manga reloaded = await second
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(reloaded, ct);
        Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeSelectedChapters_BasePlusPart_MergesInPlaceAtBasePath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        List<Chapter> parts;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, parts) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.cbz", "Chapter 20.2.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string basePath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string partPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(basePath, "base1.jpg", "base2.jpg");
        CreateCbz(partPath, "part1.jpg");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        List<Chapter> selected = await db
            .Chapters.Where(c => c.MangaId == manga.Id)
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        foreach (Chapter chapter in selected)
        {
            await db.Entry(chapter).Reference(c => c.Manga).LoadAsync(ct);
        }

        List<MergeInfo> merges = await coordinator.MergeSelectedChaptersAsync(
            selected,
            includeLatestChapters: true,
            ct
        );

        MergeInfo merge = Assert.Single(merges);
        Chapter baseRow = selected.Single(c => c.FileName == "Chapter 20.cbz");
        Assert.Equal(baseRow.Id, merge.TargetChapterId);
        Assert.Equal(baseRow.Id, merge.TargetChapterId);
        Assert.True(File.Exists(basePath));
        Assert.False(File.Exists(partPath));
        using (ZipArchive archive = ZipFile.OpenRead(basePath))
        {
            Assert.Equal(
                ["0000.jpg", "0001.jpg", "0002.jpg"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id)
            .ToListAsync(ct);
        Chapter kept = Assert.Single(rows);
        Assert.Equal(baseRow.Id, kept.Id);
        Assert.Equal("Chapter 20.cbz", kept.FileName);
        MergedChapterInfo info = await verify.MergedChapterInfos.SingleAsync(
            m => m.ChapterId == kept.Id,
            ct
        );
        Assert.Equal("20", info.MergedChapterNumber);
        Assert.Equal(["20", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_ExtendsExistingMergedWithNewPart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        List<Chapter> parts;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, parts) = await SeedAsync(
                setup,
                "Test Manga",
                [
                    "Chapter 20.cbz",
                    "Chapter 20.1.cbz",
                    "Chapter 20.2.cbz",
                    "Chapter 20.3.cbz",
                    "Chapter 21.cbz",
                ],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.3.cbz"), "p3.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "p4.png");

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Chapter mergedRow = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
                ct
            );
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
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            // The old parts were consumed by the earlier legacy merge.
            Chapter[] oldPartRows = await setup
                .Chapters.Where(c =>
                    c.MangaId == manga.Id
                    && (c.FileName == "Chapter 20.1.cbz" || c.FileName == "Chapter 20.2.cbz")
                )
                .ToArrayAsync(ct);
            setup.Chapters.RemoveRange(oldPartRows);
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0001.png", "0002.png", "0003.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.3.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(["20.1", "20.2", "20.3"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            [(0, 0), (1, 1), (2, 2)],
            info.OriginalParts.Select(p => (p.StartPageIndex, p.EndPageIndex))
        );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_WhenSaveChangesFails_RollsBackPublishedTargetAndLeavesParts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        List<Chapter> parts;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, parts) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.1.cbz"), "1.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "2.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "3.jpg");

        await using var context = new ThrowingSaveContext(_database.CreateOptions());
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(context);
        Manga loaded = await context
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.False(File.Exists(mergedPath));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_WhenExtensionPublishFailsAfterBackup_RollsBackWithoutDeadlock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.cbz", "Chapter 20.3.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        byte[] originalMergedBytes = await File.ReadAllBytesAsync(mergedPath, ct);
        CreateCbz(newPartPath, "p3.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Chapter mergedRow = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
                ct
            );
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
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem
            .When(f => f.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(call =>
            {
                string source = call.ArgAt<string>(0);
                string destination = call.ArgAt<string>(1);
                if (
                    string.Equals(destination, mergedPath, StringComparison.Ordinal)
                    && source.Contains(".merge.", StringComparison.Ordinal)
                )
                {
                    throw new IOException("injected publish failure after backup");
                }

                File.Move(source, destination, call.ArgAt<bool>(2));
            });

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(
            db,
            fileSystem: fileSystem
        );
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator
            .ProcessExistingChapterPartsForMergingAsync(loaded, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(originalMergedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.True(File.Exists(newPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(mergedPath));
        Assert.False(ChapterArchiveWriteGate.IsTracked(mergedPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_BaseInPlacePublishFailsAfterBackup_RollsBackRestoresTargetAndRetrySucceeds()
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
        string basePath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string partPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        CreateCbz(basePath, "base1.jpg", "base2.jpg");
        CreateCbz(partPath, "part1.jpg");
        CreateCbz(laterPath, "later.jpg");
        byte[] baseBefore = await File.ReadAllBytesAsync(basePath, ct);
        byte[] partBefore = await File.ReadAllBytesAsync(partPath, ct);

        IFileSystem fileSystem = CreateFailPublishAfterBackupFileSystem(basePath);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(
                db,
                fileSystem: fileSystem,
                logger: logger
            );
            Manga loaded = await db
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);

            await coordinator
                .ProcessExistingChapterPartsForMergingAsync(loaded, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        Assert.Equal(baseBefore, await File.ReadAllBytesAsync(basePath, ct));
        Assert.Equal(partBefore, await File.ReadAllBytesAsync(partPath, ct));
        Assert.True(File.Exists(laterPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains("needs attention", StringComparison.OrdinalIgnoreCase)
        );

        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
        }

        await using (ApplicationDbContext retryDb = await _database.CreateContextAsync(ct))
        {
            (ChapterMergeCoordinator retryCoordinator, _) = await CreateCoordinatorAsync(retryDb);
            Manga loaded = await retryDb
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            await retryCoordinator
                .ProcessExistingChapterPartsForMergingAsync(loaded, ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        using (ZipArchive archive = ZipFile.OpenRead(basePath))
        {
            Assert.Equal(
                ["0000.jpg", "0001.jpg", "0002.jpg"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(partPath));
        await using (ApplicationDbContext retryVerify = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo info = await retryVerify
                .MergedChapterInfos.Include(m => m.Chapter)
                .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
            Assert.Equal(["20", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledBaseInPlacePublishFailsAfterBackups_RollsBackBothTargetsAndRetrySucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedUpscaledBaseInPlaceAsync(setup, ct);
        }

        string normalSeries = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeries = Path.Combine(_upscaledRoot, "Test Manga");
        string normalBase = Path.Combine(normalSeries, "Chapter 20.cbz");
        string normalPart = Path.Combine(normalSeries, "Chapter 20.2.cbz");
        string upscaledBase = Path.Combine(upscaledSeries, "Chapter 20.cbz");
        string upscaledPart = Path.Combine(upscaledSeries, "Chapter 20.2.cbz");
        Directory.CreateDirectory(normalSeries);
        Directory.CreateDirectory(upscaledSeries);
        CreateCbz(normalBase, "normal-base-1.jpg", "normal-base-2.jpg");
        CreateCbz(normalPart, "normal-part.jpg");
        CreateCbz(upscaledBase, "upscaled-base-1.png", "upscaled-base-2.png");
        CreateCbz(upscaledPart, "upscaled-part.png");
        byte[] normalBaseBefore = await File.ReadAllBytesAsync(normalBase, ct);
        byte[] normalPartBefore = await File.ReadAllBytesAsync(normalPart, ct);
        byte[] upscaledBaseBefore = await File.ReadAllBytesAsync(upscaledBase, ct);
        byte[] upscaledPartBefore = await File.ReadAllBytesAsync(upscaledPart, ct);

        IFileSystem fileSystem = CreateFailPublishAfterBackupFileSystem(normalBase);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(
                db,
                fileSystem: fileSystem,
                logger: logger
            );
            Manga loaded = await db
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);

            await coordinator
                .ProcessExistingChapterPartsForMergingAsync(loaded, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        Assert.Equal(normalBaseBefore, await File.ReadAllBytesAsync(normalBase, ct));
        Assert.Equal(normalPartBefore, await File.ReadAllBytesAsync(normalPart, ct));
        Assert.Equal(upscaledBaseBefore, await File.ReadAllBytesAsync(upscaledBase, ct));
        Assert.Equal(upscaledPartBefore, await File.ReadAllBytesAsync(upscaledPart, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(normalSeries);
        AssertNoTempOrBackupSiblings(upscaledSeries);
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains("needs attention", StringComparison.OrdinalIgnoreCase)
        );

        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
        }

        await using (ApplicationDbContext retryDb = await _database.CreateContextAsync(ct))
        {
            (ChapterMergeCoordinator retryCoordinator, _) = await CreateCoordinatorAsync(retryDb);
            Manga loaded = await retryDb
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            await retryCoordinator
                .ProcessExistingChapterPartsForMergingAsync(loaded, ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        Assert.True(File.Exists(normalBase));
        Assert.True(File.Exists(upscaledBase));
        Assert.False(File.Exists(normalPart));
        Assert.False(File.Exists(upscaledPart));
        using (ZipArchive archive = ZipFile.OpenRead(normalBase))
        {
            Assert.Equal(
                3,
                archive.Entries.Count(entry =>
                    !entry.FullName.EndsWith('/')
                    && ImageConstants.IsSupportedImageFileName(entry.Name)
                )
            );
        }
        using (ZipArchive archive = ZipFile.OpenRead(upscaledBase))
        {
            Assert.Equal(
                3,
                archive.Entries.Count(entry =>
                    !entry.FullName.EndsWith('/')
                    && ImageConstants.IsSupportedImageFileName(entry.Name)
                )
            );
        }
        await using (ApplicationDbContext retryVerify = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo info = await retryVerify
                .MergedChapterInfos.Include(m => m.Chapter)
                .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
            Assert.Equal(["20", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_WhenMetadataWriteFails_LeavesNoTargetTempJournalOrDbChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        List<Chapter> parts;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, parts) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.1.cbz"), "1.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "2.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "3.jpg");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(Task.FromException(new IOException("injected metadata failure")));
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, metadata);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.False(File.Exists(mergedPath));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledAddition_ExtendsUpscaledArchiveAndKeepsIsUpscaled()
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
            Chapter merged = NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile);
            Chapter newPart = NewChapter("Chapter 20.3.cbz", manga, isUpscaled: true, profile);
            Chapter later = NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null);
            setup.Chapters.AddRange(merged, newPart, later);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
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
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), "0001.png", "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.3.cbz"), "new.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        CreateCbz(Path.Combine(upscaledSeriesDir, "Chapter 20.cbz"), "0001.png", "0002.png");
        CreateCbz(Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz"), "new_upscaled.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, taskQueue: taskQueue);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string upscaledMergedPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        using (ZipArchive archive = ZipFile.OpenRead(upscaledMergedPath))
        {
            Assert.Equal(
                ["0001.png", "0002.png", "0003.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz")));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.3.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.True(target.IsUpscaled);
        Assert.Equal(profile.Id, target.UpscalerProfileId);
        MergedChapterInfo info = await verify.MergedChapterInfos.SingleAsync(
            m => m.ChapterId == target.Id,
            ct
        );
        Assert.Equal(3, info.OriginalParts.Count);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledArchiveWithExtraPage_DowngradesToClearUpscaledAndQueuesFullUpscale()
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
            Chapter merged = NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile);
            Chapter newPart = NewChapter("Chapter 20.3.cbz", manga, isUpscaled: true, profile);
            Chapter later = NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null);
            setup.Chapters.AddRange(merged, newPart, later);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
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
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), "0001.png", "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.3.cbz"), "new.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        // The recorded existing ranges cover 2 pages, but the upscaled archive has an extra third
        // page: extending it would produce a page count mismatch instead of a safe requeue.
        string upscaledMergedPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(upscaledMergedPath, "0001.png", "0002.png", "0003.png");
        CreateCbz(Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz"), "new_upscaled.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, taskQueue: taskQueue);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0001.png", "0002.png", "0003.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(upscaledMergedPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.False(target.IsUpscaled);
        Assert.Null(target.UpscalerProfileId);
        await upscale
            .Received(1)
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Is<UpscaledMergeResult?>(result =>
                    result != null && !result.HasUpscaledContent
                ),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_MissingUpscaledNewPart_ClearsUpscaledAndQueuesFullUpscale()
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
            Chapter merged = NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile);
            Chapter newPart = NewChapter("Chapter 20.3.cbz", manga, isUpscaled: false, null);
            Chapter later = NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null);
            setup.Chapters.AddRange(merged, newPart, later);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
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
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), "0001.png", "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.3.cbz"), "new.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string outdatedUpscaledPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(outdatedUpscaledPath, "0001.png", "0002.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, taskQueue: taskQueue);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.False(File.Exists(outdatedUpscaledPath));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.3.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.False(target.IsUpscaled);
        Assert.Null(target.UpscalerProfileId);
        await upscale
            .Received(1)
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Is<UpscaledMergeResult?>(result =>
                    result != null && !result.HasUpscaledContent
                ),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPossibleMergeActions_ReportsBasePlusPartAndOutOfOrderAdditions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), "a.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "b.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "c.jpg");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        List<Chapter> chapters = await db
            .Chapters.Where(c => c.MangaId == manga.Id)
            .Include(c => c.Manga)
            .ToListAsync(ct);

        MergeActionInfo actions = await coordinator.GetPossibleMergeActionsAsync(
            chapters,
            includeLatestChapters: true,
            ct
        );

        Assert.True(actions.NewMergeGroups.ContainsKey("20"));
        Assert.Equal(
            ["Chapter 20.cbz", "Chapter 20.2.cbz"],
            actions.NewMergeGroups["20"].Select(c => c.FileName)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_OutOfOrderPart_RebuildsExistingMergedInNumericOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "mid.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Chapter mergedRow = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
                ct
            );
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
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.3.cbz",
                            ChapterNumber = "20.3",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.3", "20.3"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0000.png", "0001.png", "0002.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
            using Stream extensible = archive.GetEntry("0001.png")!.Open();
            using var memory = new MemoryStream();
            await extensible.CopyToAsync(memory, ct);
            Assert.Equal(
                "page bytes for mid.png",
                Encoding.UTF8.GetString(MergeTestPageFixtures.ReadPayload(memory.ToArray()))
            );
        }

        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(["20.1", "20.2", "20.3"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            [(0, 0), (1, 1), (2, 2)],
            info.OriginalParts.Select(p => (p.StartPageIndex, p.EndPageIndex))
        );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_MalformedLegacyRanges_LeavesExistingMergedUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        byte[] before = await File.ReadAllBytesAsync(mergedPath, ct);
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "mid.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Chapter mergedRow = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
                ct
            );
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
                            PageNames = ["0001.png", "0002.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.Equal(before, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify.MergedChapterInfos.SingleAsync(
            m => m.Chapter.MangaId == manga.Id,
            ct
        );
        Assert.Equal(["Chapter 20.1.cbz"], info.OriginalParts.Select(p => p.FileName));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_TargetRowRenamedDuringStaging_SaveGuardRejectsAndRollsBackMerge()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string source1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string source2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(source1, "01.png");
        CreateCbz(source2, "02.png");
        CreateCbz(laterPath, "21.png");
        byte[] source1Before = await File.ReadAllBytesAsync(source1, ct);
        byte[] source2Before = await File.ReadAllBytesAsync(source2, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        long versionBefore = MutationGateTestSupport.Version(_notUpscaledRoot);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        const string renamedFileName = "Chapter 20.1-renamed.cbz";
        string renamedRelativePath = Path.Combine("Test Manga", renamedFileName);
        bool hookInvoked = false;
        int? renamedTargetId = null;
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(plan =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                renamedTargetId = plan.TargetChapterId;
                using ApplicationDbContext concurrent = _database.CreateContext();
                Chapter row = concurrent.Chapters.Single(c => c.Id == plan.TargetChapterId!.Value);
                row.FileName = renamedFileName;
                row.RelativePath = renamedRelativePath;
                concurrent.SaveChanges();
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotNull(renamedTargetId);
        Assert.Contains(logger.Messages, message =>
            message.Contains("changed concurrently after it was loaded", StringComparison.Ordinal)
        );
        Assert.False(File.Exists(targetPath));
        Assert.Equal(source1Before, await File.ReadAllBytesAsync(source1, ct));
        Assert.Equal(source2Before, await File.ReadAllBytesAsync(source2, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        Assert.True(MutationGateTestSupport.Version(_notUpscaledRoot) > versionBefore);
        using (
            LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch([
                _notUpscaledRoot,
            ])
        )
        {
            Assert.NotNull(batch);
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter renamed = await verify.Chapters.SingleAsync(c => c.Id == renamedTargetId, ct);
        Assert.Equal(renamedFileName, renamed.FileName);
        Assert.Equal(renamedRelativePath, renamed.RelativePath);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_MissingSourcePart_LeavesNoTargetTempJournalOrDbChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.1.cbz"), "1.jpg");
        // Chapter 20.2.cbz is intentionally missing.
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.jpg");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.False(File.Exists(mergedPath));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_ConsumedRowRemovedAfterPublish_RollsBackFilesAndRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        List<Chapter> parts;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, parts) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 29.1.cbz", "Chapter 29.2.cbz", "Chapter 29.3.cbz", "Chapter 30.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 29.1.cbz"), "01.jpg", "02.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 29.2.cbz"), "01.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 29.3.cbz"), "01.jpg", "02.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 30.cbz"), "01.jpg");

        string[] partFileNames =
        [
            "Chapter 29.1.cbz",
            "Chapter 29.2.cbz",
            "Chapter 29.3.cbz",
            "Chapter 30.cbz",
        ];
        Dictionary<string, byte[]> bytesBefore = new(StringComparer.Ordinal);
        foreach (string fileName in partFileNames)
        {
            bytesBefore[fileName] = await File.ReadAllBytesAsync(
                Path.Combine(seriesDir, fileName),
                ct
            );
        }

        int removedChapterId = parts.Single(p => p.FileName == "Chapter 29.2.cbz").Id;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterTargetCommitHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                // Remove a consumed chapter row in a separate context after the merged target was
                // published but before ApplyMergeWriteToDatabaseAsync queries the consumed rows.
                using ApplicationDbContext concurrent = _database.CreateContext();
                Chapter row = concurrent.Chapters.Single(c => c.Id == removedChapterId);
                concurrent.Chapters.Remove(row);
                concurrent.SaveChanges();
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.Contains(logger.Messages, message =>
            message.Contains("consumed chapter row(s)", StringComparison.Ordinal)
            && message.Contains(removedChapterId.ToString(), StringComparison.Ordinal)
        );

        string mergedPath = Path.Combine(seriesDir, "Chapter 29.cbz");
        Assert.False(File.Exists(mergedPath));
        foreach (string fileName in partFileNames)
        {
            string path = Path.Combine(seriesDir, fileName);
            Assert.True(File.Exists(path), $"{fileName} should have been restored");
            Assert.Equal(bytesBefore[fileName], await File.ReadAllBytesAsync(path, ct));
        }

        AssertNoTempOrBackupSiblings(seriesDir);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == removedChapterId, ct));
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_WhenExtensionSaveFails_RestoresPreviousArchiveAndRetrySucceedsOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.cbz", "Chapter 20.3.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        byte[] originalMergedBytes = await File.ReadAllBytesAsync(mergedPath, ct);
        CreateCbz(newPartPath, "p3.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Chapter mergedRow = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
                ct
            );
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
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using var failingContext = new ThrowingSaveContext(_database.CreateOptions());
        (ChapterMergeCoordinator failingCoordinator, _) = await CreateCoordinatorAsync(
            failingContext
        );
        Manga loadedForFailure = await failingContext
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await failingCoordinator.ProcessExistingChapterPartsForMergingAsync(loadedForFailure, ct);

        Assert.Equal(originalMergedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.True(File.Exists(newPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );

        await using ApplicationDbContext retryDb = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator retryCoordinator, _) = await CreateCoordinatorAsync(retryDb);
        Manga loadedForRetry = await retryDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await retryCoordinator.ProcessExistingChapterPartsForMergingAsync(loadedForRetry, ct);

        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0001.png", "0002.png", "0003.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(newPartPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(3, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeSelectedChapters_UsesStoredRowDirectory_AndRefusesEscapingRelativePaths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = null,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Title/With/Slash",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.1.cbz",
                    RelativePath = "Custom Stored Dir/Chapter 20.1.cbz",
                    Manga = manga,
                }
            );
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = "Custom Stored Dir/Chapter 20.2.cbz",
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string storedDir = Path.Combine(_notUpscaledRoot, "Custom Stored Dir");
        CreateCbz(Path.Combine(storedDir, "Chapter 20.1.cbz"), "1.jpg");
        CreateCbz(Path.Combine(storedDir, "Chapter 20.2.cbz"), "2.jpg");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        List<Chapter> selected = await db
            .Chapters.Where(c => c.MangaId == manga.Id)
            .Include(c => c.Manga)
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);

        List<MergeInfo> merges = await coordinator.MergeSelectedChaptersAsync(
            selected,
            includeLatestChapters: true,
            ct
        );

        Assert.Single(merges);
        Assert.True(File.Exists(Path.Combine(storedDir, "Chapter 20.cbz")));
        Assert.False(Directory.Exists(Path.Combine(_notUpscaledRoot, "Title%2FWith%2FSlash")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.Equal("Custom Stored Dir/Chapter 20.cbz", target.RelativePath);

        // Escaping relative paths are refused before any file or row changes.
        Library escapeLibrary;
        Manga escapeManga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            escapeLibrary = new Library
            {
                Name = "Escape Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = null,
                MergeChapterParts = true,
            };
            escapeManga = new Manga
            {
                PrimaryTitle = "Escape Manga",
                Library = escapeLibrary,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(escapeLibrary);
            setup.MangaSeries.Add(escapeManga);
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 5.1.cbz",
                    RelativePath = "../outside/Chapter 5.1.cbz",
                    Manga = escapeManga,
                }
            );
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 5.2.cbz",
                    RelativePath = "../outside/Chapter 5.2.cbz",
                    Manga = escapeManga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext escapeDb = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator escapeCoordinator, _) = await CreateCoordinatorAsync(escapeDb);
        List<Chapter> escapeSelected = await escapeDb
            .Chapters.Where(c => c.MangaId == escapeManga.Id)
            .Include(c => c.Manga)
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        await escapeCoordinator.MergeSelectedChaptersAsync(
            escapeSelected,
            includeLatestChapters: true,
            ct
        );
        Assert.False(File.Exists(Path.Combine(_root, "outside", "Chapter 5.cbz")));
        Assert.Equal(2, await escapeDb.Chapters.CountAsync(c => c.MangaId == escapeManga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_WhenMetadataChangesPageSet_RefusesBeforePublish()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.1.cbz"), "1.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "2.jpg");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.jpg");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(callInfo =>
            {
                string staging = callInfo.ArgAt<string>(0);
                using ZipArchive archive = ZipFile.Open(staging, ZipArchiveMode.Update);
                ZipArchiveEntry entry = archive.CreateEntry("unexpected.png");
                using Stream stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes("unexpected"));
                return Task.CompletedTask;
            });
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, metadata);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.False(File.Exists(mergedPath));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPossibleMergeActions_ListsOutOfOrderAdditionToExistingMerged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedAsync(
                setup,
                "Test Manga",
                ["Chapter 20.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), "0001.png", "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "mid.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Chapter mergedRow = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
                ct
            );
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
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.3.cbz",
                            ChapterNumber = "20.3",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.3", "20.3"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        List<Chapter> inputs = await db
            .Chapters.Where(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.2.cbz")
            .Include(c => c.Manga)
            .ToListAsync(ct);
        inputs.AddRange(
            await db
                .Chapters.Where(c => c.MangaId == manga.Id && c.FileName == "Chapter 21.cbz")
                .Include(c => c.Manga)
                .ToListAsync(ct)
        );

        MergeActionInfo actions = await coordinator.GetPossibleMergeActionsAsync(
            inputs,
            includeLatestChapters: true,
            ct
        );

        Assert.True(actions.AdditionsToExistingMerged.ContainsKey("20"));
        Assert.Equal(
            ["Chapter 20.2.cbz"],
            actions.AdditionsToExistingMerged["20"].Select(c => c.FileName)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_WhenLibraryRootIsVolumeRoot_RefusesWithoutFilesOrDbChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string volumeRoot = Path.GetPathRoot(_root)!;
        Manga manga;
        string part1Path;
        string part2Path;
        string targetPath;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            string actualSeriesDir = Path.Combine(_root, "volume-series");
            Directory.CreateDirectory(actualSeriesDir);
            part1Path = Path.Combine(actualSeriesDir, "Chapter 20.1.cbz");
            part2Path = Path.Combine(actualSeriesDir, "Chapter 20.2.cbz");
            targetPath = Path.Combine(actualSeriesDir, "Chapter 20.cbz");
            CreateCbz(part1Path, "0001.png");
            CreateCbz(part2Path, "0002.png");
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
                    FileName = "Chapter 20.1.cbz",
                    RelativePath = Path.GetRelativePath(volumeRoot, part1Path),
                    Manga = manga,
                }
            );
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = Path.GetRelativePath(volumeRoot, part2Path),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.Contains(logger.Messages, message =>
            message.Contains("filesystem/volume root", StringComparison.OrdinalIgnoreCase)
        );
        Assert.True(File.Exists(part1Path));
        Assert.True(File.Exists(part2Path));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(volumeRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(
            ["Chapter 20.1.cbz", "Chapter 20.2.cbz"],
            await verify
                .Chapters.Where(c => c.MangaId == manga.Id)
                .OrderBy(c => c.FileName)
                .Select(c => c.FileName)
                .ToListAsync(ct)
        );
    }

    private static Chapter NewChapter(
        string fileName,
        Manga manga,
        bool isUpscaled = false,
        UpscalerProfile? profile = null
    ) =>
        new()
        {
            FileName = fileName,
            RelativePath = Path.Combine("Test Manga", fileName),
            Manga = manga,
            IsUpscaled = isUpscaled,
            UpscalerProfile = profile,
        };

    private static string[] LargeSeriesFileNames() =>
        Enumerable
            .Range(1, 25)
            .Where(number => number != 20)
            .Select(number => $"Chapter {number}.cbz")
            .Concat(["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Extra.cbz"])
            .ToArray();

    private static void CreateStructurallyInvalidCbz(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using Stream stream = archive.CreateEntry("0001.png").Open();
        byte[] invalidImage = Encoding.UTF8.GetBytes("not a structurally valid image");
        stream.Write(invalidImage);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPossibleMergeActions_LargeSeries_ProbesOnlyCandidatePairAndTargetWithoutFullValidation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string[] fileNames = LargeSeriesFileNames();
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(setup, "Test Manga", fileNames, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        foreach (string fileName in fileNames)
        {
            CreateCbz(Path.Combine(seriesDir, fileName), "01.png");
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        List<Chapter> allChapters = loaded.Chapters.ToList();
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.GetFullPath(Path.Combine(seriesDir, "Chapter 20.1.cbz")),
            Path.GetFullPath(Path.Combine(seriesDir, "Chapter 20.2.cbz")),
            Path.GetFullPath(Path.Combine(seriesDir, "Chapter 20.cbz")),
        };

        var metrics = new ChapterMergeProbeMetrics();
        MergeActionInfo actions;
        using (ChapterMergeFileProbe.BeginMetricsScope(metrics))
        {
            actions = await coordinator.GetPossibleMergeActionsAsync(
                allChapters,
                includeLatestChapters: false,
                ct
            );
        }

        Assert.True(actions.NewMergeGroups.TryGetValue("20", out List<Chapter>? group));
        Assert.Equal(
            ["Chapter 20.1.cbz", "Chapter 20.2.cbz"],
            group.Select(chapter => chapter.FileName).OrderBy(name => name, StringComparer.Ordinal)
        );
        Assert.Equal(0, metrics.FullProbeCount);
        Assert.Equal(3, metrics.LightProbeCount);
        Assert.Equal(0, metrics.HashCount);
        Assert.Equal(0, metrics.StructuralValidationCount);
        Assert.Equal(
            allowed,
            metrics.LightProbePaths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal)
        );

        var groupsMetrics = new ChapterMergeProbeMetrics();
        Dictionary<string, List<Chapter>> validGroups;
        using (ChapterMergeFileProbe.BeginMetricsScope(groupsMetrics))
        {
            validGroups = await coordinator.GetValidMergeGroupsAsync(
                allChapters,
                includeLatestChapters: false,
                ct
            );
        }

        Assert.True(validGroups.TryGetValue("20", out List<Chapter>? validGroup));
        Assert.Equal(2, validGroup.Count);
        Assert.Equal(0, groupsMetrics.FullProbeCount);
        Assert.Equal(3, groupsMetrics.LightProbeCount);
        Assert.Equal(0, groupsMetrics.HashCount);
        Assert.Equal(0, groupsMetrics.StructuralValidationCount);
        Assert.Equal(
            allowed,
            groupsMetrics.LightProbePaths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_LargeSeries_FullProbesOnlySelectedInputsAndTarget_WithRealHashes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string[] fileNames = LargeSeriesFileNames();
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(setup, "Test Manga", fileNames, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        foreach (string fileName in fileNames)
        {
            CreateCbz(Path.Combine(seriesDir, fileName), "01.png");
        }

        string part1Path = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string part2Path = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string expectedPart1Hash = ContentHash.ComputeSha256Hex(
            await File.ReadAllBytesAsync(part1Path, ct)
        );
        string expectedPart2Hash = ContentHash.ComputeSha256Hex(
            await File.ReadAllBytesAsync(part2Path, ct)
        );
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.GetFullPath(part1Path),
            Path.GetFullPath(part2Path),
            Path.GetFullPath(targetPath),
        };

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        var metrics = new ChapterMergeProbeMetrics();
        using (ChapterMergeFileProbe.BeginMetricsScope(metrics))
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(part1Path));
        Assert.False(File.Exists(part2Path));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 21.cbz")));
        Assert.Equal(3, metrics.FullProbeCount);
        Assert.Equal(3, metrics.LightProbeCount);
        Assert.Equal(
            allowed,
            metrics.FullProbePaths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal)
        );
        Assert.Equal(
            allowed,
            metrics.LightProbePaths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal)
        );
        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal)
            {
                Path.GetFullPath(part1Path),
                Path.GetFullPath(part2Path),
            },
            metrics.HashPaths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal)
        );
        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal)
            {
                Path.GetFullPath(part1Path),
                Path.GetFullPath(part2Path),
            },
            metrics
                .StructuralValidationPaths.Select(Path.GetFullPath)
                .ToHashSet(StringComparer.Ordinal)
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Dictionary<string, string?> hashes = info.OriginalParts.ToDictionary(
            part => part.ChapterNumber,
            part => part.ContentHash
        );
        Assert.Equal(expectedPart1Hash, hashes["20.1"]);
        Assert.Equal(expectedPart2Hash, hashes["20.2"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeSelectedChapters_LargeSeries_FullProbesOnlySelectedPairAndTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string[] fileNames = LargeSeriesFileNames();
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(setup, "Test Manga", fileNames, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        foreach (string fileName in fileNames)
        {
            CreateCbz(Path.Combine(seriesDir, fileName), "01.png");
        }

        string part1Path = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string part2Path = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.GetFullPath(part1Path),
            Path.GetFullPath(part2Path),
            Path.GetFullPath(targetPath),
        };

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        List<Chapter> selected = await db
            .Chapters.Where(chapter =>
                chapter.MangaId == manga.Id
                && (
                    chapter.FileName == "Chapter 20.1.cbz" || chapter.FileName == "Chapter 20.2.cbz"
                )
            )
            .ToListAsync(ct);

        var metrics = new ChapterMergeProbeMetrics();
        List<MergeInfo> merges;
        using (ChapterMergeFileProbe.BeginMetricsScope(metrics))
        {
            merges = await coordinator.MergeSelectedChaptersAsync(
                selected,
                includeLatestChapters: true,
                ct
            );
        }

        Assert.Single(merges);
        Assert.True(File.Exists(targetPath));
        Assert.Equal(3, metrics.FullProbeCount);
        Assert.Equal(3, metrics.LightProbeCount);
        Assert.Equal(
            allowed,
            metrics.FullProbePaths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal)
        );
        Assert.Equal(
            allowed,
            metrics.LightProbePaths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal)
        );
        Assert.Equal(2, metrics.HashCount);
        Assert.Equal(2, metrics.StructuralValidationCount);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_StructurallyInvalidCandidate_RefusesBeforeJournalAndPreservesInputs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string[] fileNames = ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"];
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(setup, "Test Manga", fileNames, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string part1Path = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string part2Path = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string nonCandidatePath = Path.Combine(seriesDir, "Chapter 21.cbz");
        CreateCbz(part1Path, "01.png");
        CreateStructurallyInvalidCbz(part2Path);
        CreateCbz(nonCandidatePath, "01.png");
        byte[] part1Bytes = await File.ReadAllBytesAsync(part1Path, ct);
        byte[] part2Bytes = await File.ReadAllBytesAsync(part2Path, ct);
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.GetFullPath(part1Path),
            Path.GetFullPath(part2Path),
            Path.GetFullPath(targetPath),
        };

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        var metrics = new ChapterMergeProbeMetrics();
        using (ChapterMergeFileProbe.BeginMetricsScope(metrics))
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.False(File.Exists(targetPath));
        Assert.Equal(part1Bytes, await File.ReadAllBytesAsync(part1Path, ct));
        Assert.Equal(part2Bytes, await File.ReadAllBytesAsync(part2Path, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(metrics.FullProbePaths.Select(Path.GetFullPath), path =>
            path == Path.GetFullPath(nonCandidatePath)
        );
        Assert.DoesNotContain(metrics.LightProbePaths.Select(Path.GetFullPath), path =>
            path == Path.GetFullPath(nonCandidatePath)
        );
        Assert.Subset(
            allowed,
            metrics.FullProbePaths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal)
        );
        Assert.Equal(3, metrics.FullProbeCount);
        Assert.Equal(3, metrics.LightProbeCount);
        Assert.Equal(2, metrics.HashCount);
        Assert.Equal(2, metrics.StructuralValidationCount);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(
            3,
            await verify.Chapters.CountAsync(chapter => chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_RepeatedSeriesWithoutJournals_WalksLibraryRootAtMostOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var mangaIds = new List<int>();
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            foreach (string title in new[] { "Series A", "Series B", "Series C" })
            {
                var manga = new Manga
                {
                    PrimaryTitle = title,
                    Library = library,
                    MergeChapterParts = true,
                };
                setup.MangaSeries.Add(manga);
                setup.Chapters.Add(
                    new Chapter
                    {
                        FileName = "Chapter 1.cbz",
                        RelativePath = Path.Combine(title, "Chapter 1.cbz"),
                        Manga = manga,
                    }
                );
            }

            await setup.SaveChangesAsync(ct);
            mangaIds = await setup.MangaSeries.Select(m => m.Id).ToListAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        List<Manga> loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Where(m => mangaIds.Contains(m.Id))
            .OrderBy(m => m.Id)
            .ToListAsync(ct);
        var metrics = new ChapterMergeJournalWalkMetrics();
        using (ChapterMergeJournal.BeginWalkMetricsScope(metrics))
        {
            foreach (Manga manga in loaded)
            {
                await coordinator.ProcessExistingChapterPartsForMergingAsync(manga, ct);
            }
        }

        Assert.Equal(1, metrics.RecursiveWalkCount);
        Assert.Equal(
            Path.GetFullPath(_notUpscaledRoot),
            Path.GetFullPath(metrics.RecursiveWalkRoots[0])
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_RepeatedSeriesWithMergedJournals_WalksLibraryRootAtMostTwice()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var mangaIds = new List<int>();
        string[] titles = ["Series A", "Series B", "Series C"];
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            foreach (string title in titles)
            {
                var manga = new Manga
                {
                    PrimaryTitle = title,
                    Library = library,
                    MergeChapterParts = true,
                };
                setup.MangaSeries.Add(manga);
                setup.Chapters.AddRange(
                    new Chapter
                    {
                        FileName = "Chapter 20.1.cbz",
                        RelativePath = Path.Combine(title, "Chapter 20.1.cbz"),
                        Manga = manga,
                    },
                    new Chapter
                    {
                        FileName = "Chapter 20.2.cbz",
                        RelativePath = Path.Combine(title, "Chapter 20.2.cbz"),
                        Manga = manga,
                    },
                    new Chapter
                    {
                        FileName = "Chapter 21.cbz",
                        RelativePath = Path.Combine(title, "Chapter 21.cbz"),
                        Manga = manga,
                    }
                );
            }

            await setup.SaveChangesAsync(ct);
            mangaIds = await setup.MangaSeries.OrderBy(m => m.Id).Select(m => m.Id).ToListAsync(ct);
        }

        foreach (string title in titles)
        {
            string seriesDir = Path.Combine(_notUpscaledRoot, title);
            CreateCbz(Path.Combine(seriesDir, "Chapter 20.1.cbz"), "01.png");
            CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "02.png");
            CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        List<Manga> loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Where(m => mangaIds.Contains(m.Id))
            .OrderBy(m => m.Id)
            .ToListAsync(ct);
        var metrics = new ChapterMergeJournalWalkMetrics();
        using (ChapterMergeJournal.BeginWalkMetricsScope(metrics))
        {
            foreach (Manga manga in loaded)
            {
                await coordinator.ProcessExistingChapterPartsForMergingAsync(manga, ct);
            }
        }

        foreach (string title in titles)
        {
            string seriesDir = Path.Combine(_notUpscaledRoot, title);
            Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.cbz")));
            Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
            Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        }

        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.InRange(metrics.RecursiveWalkCount, 1, 2);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_SourceReplacedBeforeWriter_RefusesBeforeMutationAndRecordsVerifiedHashOnSuccess()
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
        string sourcePath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string otherPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(sourcePath, "01.png");
        CreateCbz(otherPath, "02.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);
        byte[] replacementBytes;

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(sourcePath, ("01.png", "replacement source payload"));
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        replacementBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        Assert.NotEqual(sourceBefore, replacementBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains("changed after planning", StringComparison.Ordinal)
        );
        Assert.False(File.Exists(targetPath));
        Assert.True(File.Exists(otherPath));
        Assert.Equal(replacementBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        }

        // The source replacement is itself a valid archive; an unchanged re-run merges it and the
        // persisted original part hash equals the actual verified source bytes.
        string expectedOtherSourceHash = ContentHash.ComputeSha256Hex(
            await File.ReadAllBytesAsync(otherPath, ct)
        );
        await using ApplicationDbContext retryDb = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator retryCoordinator, _) = await CreateCoordinatorAsync(retryDb);
        Manga reloaded = await retryDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await retryCoordinator.ProcessExistingChapterPartsForMergingAsync(reloaded, ct);

        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        string replacementHash = ContentHash.ComputeSha256Hex(replacementBytes);
        await using ApplicationDbContext verified = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verified
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(
            replacementHash,
            info.OriginalParts.Single(p => p.ChapterNumber == "20.1").ContentHash
        );
        Assert.Equal(
            expectedOtherSourceHash,
            info.OriginalParts.Single(p => p.ChapterNumber == "20.2").ContentHash
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_TargetReplacedBeforeWriter_RefusesBeforeMutation()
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
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.1.cbz"), "01.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "02.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        Assert.True(File.Exists(targetPath));
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);

        await using (ApplicationDbContext addPart = await _database.CreateContextAsync(ct))
        {
            Manga tracked = await addPart
                .MangaSeries.Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            addPart.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.3.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
                    Manga = tracked,
                }
            );
            await addPart.SaveChangesAsync(ct);
        }

        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        CreateCbz(newPartPath, "03.png");
        byte[] replacementTargetBytes;

        await using ApplicationDbContext extendDb = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator extendCoordinator, _) = await CreateCoordinatorAsync(
            extendDb,
            logger: logger
        );
        Manga reloaded = await extendDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                // Same page names/count as the planned existing merged target, different bytes.
                CreateCbzWithPayloads(
                    targetPath,
                    ("0000.png", "replacement target page 0"),
                    ("0001.png", "replacement target page 1")
                );
            })
        )
        {
            await extendCoordinator.ProcessExistingChapterPartsForMergingAsync(reloaded, ct);
        }

        Assert.True(hookInvoked);
        replacementTargetBytes = await File.ReadAllBytesAsync(targetPath, ct);
        Assert.NotEqual(targetBefore, replacementTargetBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains("target archive changed after planning", StringComparison.Ordinal)
        );
        Assert.Equal(replacementTargetBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(newPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
        Assert.True(
            await verify.Chapters.AnyAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.3.cbz",
                ct
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledTargetReplacedBeforeWriter_RefusesBeforeMutationAndPreservesInputs()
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
            Chapter merged = NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile);
            Chapter newPart = NewChapter("Chapter 20.3.cbz", manga, isUpscaled: true, profile);
            Chapter later = NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null);
            setup.Chapters.AddRange(merged, newPart, later);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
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
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        CreateCbz(upscaledNewPartPath, "new_upscaled.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] upscaledTargetBefore = await File.ReadAllBytesAsync(upscaledTargetPath, ct);
        byte[] upscaledNewPartBefore = await File.ReadAllBytesAsync(upscaledNewPartPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                // Same page count and page names as the probed upscaled target, different bytes.
                CreateCbzWithPayloads(
                    upscaledTargetPath,
                    ("0000.png", "swapped upscaled page 0"),
                    ("0001.png", "swapped upscaled page 1")
                );
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        byte[] swappedBytes = await File.ReadAllBytesAsync(upscaledTargetPath, ct);
        Assert.NotEqual(upscaledTargetBefore, swappedBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive changed after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(upscaledNewPartBefore, await File.ReadAllBytesAsync(upscaledNewPartPath, ct));
        Assert.True(File.Exists(laterPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            MergedChapterInfo info = await verify
                .MergedChapterInfos.Include(m => m.Chapter)
                .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
            Assert.Equal(2, info.OriginalParts.Count);
        }

        // The swapped archive becomes the new planning baseline on retry and then merges cleanly.
        await using ApplicationDbContext retryDb = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator retryCoordinator, _) = await CreateCoordinatorAsync(retryDb);
        Manga reloaded = await retryDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await retryCoordinator.ProcessExistingChapterPartsForMergingAsync(reloaded, ct);

        Assert.True(File.Exists(upscaledTargetPath));
        using (ZipArchive archive = ZipFile.OpenRead(upscaledTargetPath))
        {
            Assert.Equal(
                3,
                archive.Entries.Count(entry =>
                    !entry.FullName.EndsWith('/')
                    && ImageConstants.IsSupportedImageFileName(entry.Name)
                )
            );
        }
        Assert.False(File.Exists(upscaledNewPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledSourceReplacedBeforeWriter_RefusesBeforeMutationAndPreservesInputs()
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
            Chapter merged = NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile);
            Chapter newPart = NewChapter("Chapter 20.3.cbz", manga, isUpscaled: true, profile);
            Chapter later = NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null);
            setup.Chapters.AddRange(merged, newPart, later);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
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
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        CreateCbz(upscaledNewPartPath, "new_upscaled.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] upscaledTargetBefore = await File.ReadAllBytesAsync(upscaledTargetPath, ct);
        byte[] upscaledNewPartBefore = await File.ReadAllBytesAsync(upscaledNewPartPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledNewPartPath,
                    ("new_upscaled.png", "swapped upscaled source payload")
                );
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        byte[] swappedSourceBytes = await File.ReadAllBytesAsync(upscaledNewPartPath, ct);
        Assert.NotEqual(upscaledNewPartBefore, swappedSourceBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled source archive changed after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(upscaledTargetBefore, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.Equal(swappedSourceBytes, await File.ReadAllBytesAsync(upscaledNewPartPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_JournalScanFailureUnderSession_ReleasesLibraryMutationGate()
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
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.1.cbz"), "0001.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string malformedJournal = ChapterMergeJournal.GetJournalPath(targetPath, "leakscan1");
        await File.WriteAllTextAsync(malformedJournal, "not json", ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        int scans = 0;
        using (
            ChapterMergeJournal.BeginJournalCacheAfterScanHookForTest(_ =>
            {
                scans++;
                if (scans >= 2)
                {
                    throw new IOException("injected journal scan failure under held session");
                }
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.Equal(2, scans);
        Assert.True(File.Exists(malformedJournal));
        Assert.False(File.Exists(targetPath));
        Assert.Contains(logger.Messages, message =>
            message.Contains("injected journal scan failure", StringComparison.Ordinal)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));

        File.Delete(malformedJournal);
        await using ApplicationDbContext retryDb = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator retryCoordinator, _) = await CreateCoordinatorAsync(retryDb);
        Manga reloaded = await retryDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await retryCoordinator
            .ProcessExistingChapterPartsForMergingAsync(reloaded, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_ClearUpscaledAndRequeue_CorruptUpscaledTarget_StillClearsAndQueuesFullUpscale()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedMixedUpscaledMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateStructurallyInvalidCbz(upscaledTargetPath);
        string staleUpscaledPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateStructurallyInvalidCbz(staleUpscaledPartPath);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, taskQueue: taskQueue, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.False(File.Exists(upscaledTargetPath));
        Assert.False(File.Exists(staleUpscaledPartPath));
        Assert.True(File.Exists(mergedPath));
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains("upscaled target archive is not valid", StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.False(target.IsUpscaled);
        Assert.Null(target.UpscalerProfileId);
        await upscale
            .Received(1)
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Is<UpscaledMergeResult?>(result =>
                    result != null && !result.HasUpscaledContent
                ),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_ClearUpscaledAndRequeue_UpscaledTargetChangedBeforeWriter_StillClearsAndQueuesFullUpscale()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedMixedUpscaledMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(upscaledTargetPath, "0001.png", "0002.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, taskQueue: taskQueue, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledTargetPath,
                    ("0001.png", "changed upscaled page 1"),
                    ("0002.png", "changed upscaled page 2")
                );
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.False(File.Exists(upscaledTargetPath));
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains(
                "upscaled target archive changed after planning",
                StringComparison.Ordinal
            )
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.False(target.IsUpscaled);
        Assert.Null(target.UpscalerProfileId);
        await upscale
            .Received(1)
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Is<UpscaledMergeResult?>(result =>
                    result != null && !result.HasUpscaledContent
                ),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledBaseInPlaceTargetAppearsBeforeWriter_RefusesBeforeMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedUpscaledBaseInPlaceAsync(setup, ct);
        }

        string normalSeriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(normalSeriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string normalTarget = Path.Combine(normalSeriesDir, "Chapter 20.cbz");
        string normalPart = Path.Combine(normalSeriesDir, "Chapter 20.2.cbz");
        string laterPath = Path.Combine(normalSeriesDir, "Chapter 21.cbz");
        string upscaledTarget = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledPart = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        CreateCbz(normalTarget, "base1.jpg", "base2.jpg");
        CreateCbz(normalPart, "part1.jpg");
        CreateCbz(laterPath, "later.jpg");
        CreateCbz(upscaledPart, "upscaled-part.png");
        byte[] normalTargetBefore = await File.ReadAllBytesAsync(normalTarget, ct);
        byte[] normalPartBefore = await File.ReadAllBytesAsync(normalPart, ct);
        byte[] upscaledPartBefore = await File.ReadAllBytesAsync(upscaledPart, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] appearedUpscaledTarget = [];
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(upscaledTarget, "upscaled-base-1.png", "upscaled-base-2.png");
                appearedUpscaledTarget = File.ReadAllBytes(upscaledTarget);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEmpty(appearedUpscaledTarget);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "no validated planning facts are available for the pre-existing upscaled target archive",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(normalTargetBefore, await File.ReadAllBytesAsync(normalTarget, ct));
        Assert.Equal(normalPartBefore, await File.ReadAllBytesAsync(normalPart, ct));
        Assert.Equal(upscaledPartBefore, await File.ReadAllBytesAsync(upscaledPart, ct));
        Assert.Equal(appearedUpscaledTarget, await File.ReadAllBytesAsync(upscaledTarget, ct));
        Assert.True(File.Exists(laterPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(normalSeriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_NewMergeUpscaledLeftoverTargetAppearsBeforeWriter_RefusesBeforeMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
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
            setup.Chapters.AddRange(
                NewChapter("Chapter 20.1.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 20.2.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null)
            );
            await setup.SaveChangesAsync(ct);
        }

        string normalSeriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(normalSeriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string normalPart1 = Path.Combine(normalSeriesDir, "Chapter 20.1.cbz");
        string normalPart2 = Path.Combine(normalSeriesDir, "Chapter 20.2.cbz");
        string normalTarget = Path.Combine(normalSeriesDir, "Chapter 20.cbz");
        string laterPath = Path.Combine(normalSeriesDir, "Chapter 21.cbz");
        string upscaledPart1 = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string upscaledPart2 = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        string upscaledTarget = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(normalPart1, "part1.png");
        CreateCbz(normalPart2, "part2.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledPart1, "upscaled-part1.png");
        CreateCbz(upscaledPart2, "upscaled-part2.png");
        byte[] normalPart1Before = await File.ReadAllBytesAsync(normalPart1, ct);
        byte[] normalPart2Before = await File.ReadAllBytesAsync(normalPart2, ct);
        byte[] upscaledPart1Before = await File.ReadAllBytesAsync(upscaledPart1, ct);
        byte[] upscaledPart2Before = await File.ReadAllBytesAsync(upscaledPart2, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] appearedUpscaledTarget = [];
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(upscaledTarget, "leftover.png");
                appearedUpscaledTarget = File.ReadAllBytes(upscaledTarget);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEmpty(appearedUpscaledTarget);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "no validated planning facts are available for the pre-existing upscaled target archive",
                StringComparison.Ordinal
            )
        );
        Assert.False(File.Exists(normalTarget));
        Assert.Equal(normalPart1Before, await File.ReadAllBytesAsync(normalPart1, ct));
        Assert.Equal(normalPart2Before, await File.ReadAllBytesAsync(normalPart2, ct));
        Assert.Equal(upscaledPart1Before, await File.ReadAllBytesAsync(upscaledPart1, ct));
        Assert.Equal(upscaledPart2Before, await File.ReadAllBytesAsync(upscaledPart2, ct));
        Assert.Equal(appearedUpscaledTarget, await File.ReadAllBytesAsync(upscaledTarget, ct));
        Assert.True(File.Exists(laterPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(normalSeriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_AllUpscaledMissingUpscaledSourceAppearsBeforeWriter_RefusesBeforeMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        // The upscaled new part is intentionally absent during planning.
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        byte[] upscaledTargetBefore = await File.ReadAllBytesAsync(upscaledTargetPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] appearedUpscaledSource = [];
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledNewPartPath,
                    ("new_upscaled.png", "upscaled source appeared after planning")
                );
                appearedUpscaledSource = File.ReadAllBytes(upscaledNewPartPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEmpty(appearedUpscaledSource);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled source archive appeared after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(upscaledTargetBefore, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.Equal(appearedUpscaledSource, await File.ReadAllBytesAsync(upscaledNewPartPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
        Chapter target = await verify
            .Chapters.Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.FileName == "Chapter 20.cbz", ct);
        Assert.True(target.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_AllUpscaledMissingUpscaledSource_StillDowngradesToClearAndRequeue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, taskQueue: taskQueue, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(upscaledTargetPath));
        Assert.False(File.Exists(upscaledNewPartPath));
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains("appeared after planning", StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify
            .Chapters.Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz", ct);
        Assert.False(target.IsUpscaled);
        Assert.Null(target.UpscalerProfileId);
        await upscale
            .Received(1)
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Is<UpscaledMergeResult?>(result =>
                    result != null && !result.HasUpscaledContent
                ),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_SourceReplacedAfterWriterPreflight_RefusesBeforeMutationAndPreservesInputs()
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
        string sourcePath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string otherPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(sourcePath, "01.png");
        CreateCbz(otherPath, "02.png");
        CreateCbz(laterPath, "21.png");
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);
        byte[] otherBefore = await File.ReadAllBytesAsync(otherPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    sourcePath,
                    ("01.png", "swapped normal source after writer preflight")
                );
                swappedBytes = File.ReadAllBytes(sourcePath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEqual(sourceBefore, swappedBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains("source archive changed after planning", StringComparison.Ordinal)
        );
        Assert.False(File.Exists(targetPath));
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Equal(otherBefore, await File.ReadAllBytesAsync(otherPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        }

        string swappedHash = ContentHash.ComputeSha256Hex(swappedBytes);
        string otherHash = ContentHash.ComputeSha256Hex(otherBefore);
        await using ApplicationDbContext retryDb = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator retryCoordinator, _) = await CreateCoordinatorAsync(retryDb);
        Manga reloaded = await retryDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await retryCoordinator.ProcessExistingChapterPartsForMergingAsync(reloaded, ct);

        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.False(File.Exists(otherPath));
        await using ApplicationDbContext verified = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verified
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(
            swappedHash,
            info.OriginalParts.Single(p => p.ChapterNumber == "20.1").ContentHash
        );
        Assert.Equal(
            otherHash,
            info.OriginalParts.Single(p => p.ChapterNumber == "20.2").ContentHash
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledSourceReplacedAfterWriterPreflight_RefusesBeforeMutationAndPreservesInputs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        CreateCbz(upscaledNewPartPath, "new_upscaled.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        byte[] upscaledTargetBefore = await File.ReadAllBytesAsync(upscaledTargetPath, ct);
        byte[] upscaledNewPartBefore = await File.ReadAllBytesAsync(upscaledNewPartPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledNewPartPath,
                    ("new_upscaled.png", "swapped upscaled source after writer preflight")
                );
                swappedBytes = File.ReadAllBytes(upscaledNewPartPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEqual(upscaledNewPartBefore, swappedBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled source archive changed after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(upscaledTargetBefore, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(upscaledNewPartPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_TargetReplacedAfterWriterPreflight_RefusesBeforeMutationAndPreservesInputs()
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
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.1.cbz"), "01.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "02.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");

        await using (ApplicationDbContext firstDb = await _database.CreateContextAsync(ct))
        {
            (ChapterMergeCoordinator firstCoordinator, _) = await CreateCoordinatorAsync(firstDb);
            Manga firstLoaded = await firstDb
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            await firstCoordinator.ProcessExistingChapterPartsForMergingAsync(firstLoaded, ct);
        }

        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        Assert.True(File.Exists(targetPath));
        await using (ApplicationDbContext addPartDb = await _database.CreateContextAsync(ct))
        {
            Manga tracked = await addPartDb
                .MangaSeries.Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            addPartDb.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.3.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
                    Manga = tracked,
                }
            );
            await addPartDb.SaveChangesAsync(ct);
        }

        CreateCbz(newPartPath, "new.png");
        List<string> targetPageNames;
        using (ZipArchive archive = ZipFile.OpenRead(targetPath))
        {
            targetPageNames = archive
                .Entries.Where(e =>
                    !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                )
                .Select(e => e.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
        }

        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    targetPath,
                    targetPageNames
                        .Select((name, index) => (name, $"swapped target payload {index}"))
                        .ToArray()
                );
                swappedBytes = File.ReadAllBytes(targetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEqual(targetBefore, swappedBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains("target archive changed after planning", StringComparison.Ordinal)
        );
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
        Assert.True(
            await verify.Chapters.AnyAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.3.cbz",
                ct
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledTargetReplacedAfterWriterPreflight_RefusesBeforeMutationAndPreservesInputs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        CreateCbz(upscaledNewPartPath, "new_upscaled.png");

        List<string> upscaledTargetPageNames;
        using (ZipArchive archive = ZipFile.OpenRead(upscaledTargetPath))
        {
            upscaledTargetPageNames = archive
                .Entries.Where(e =>
                    !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                )
                .Select(e => e.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
        }

        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        byte[] upscaledTargetBefore = await File.ReadAllBytesAsync(upscaledTargetPath, ct);
        byte[] upscaledNewPartBefore = await File.ReadAllBytesAsync(upscaledNewPartPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledTargetPath,
                    upscaledTargetPageNames
                        .Select((name, index) => (name, $"swapped upscaled target {index}"))
                        .ToArray()
                );
                swappedBytes = File.ReadAllBytes(upscaledTargetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEqual(upscaledTargetBefore, swappedBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive changed after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.Equal(upscaledNewPartBefore, await File.ReadAllBytesAsync(upscaledNewPartPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_WhenAnotherWriterHoldsAnUpscaledSourceGate_MergeWaitsForSourceGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.3.cbz"), "new.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        CreateCbz(upscaledNewPartPath, "new_upscaled.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] upscaledTargetBefore = await File.ReadAllBytesAsync(upscaledTargetPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [upscaledNewPartPath],
            ct
        );
        Task mergeTask;
        try
        {
            mergeTask = coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
            await ChapterArchiveWriteGate
                .WaitForReferencesAtLeastAsync([upscaledNewPartPath], expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(mergeTask.IsCompleted);
            Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
            Assert.Equal(
                upscaledTargetBefore,
                await File.ReadAllBytesAsync(upscaledTargetPath, ct)
            );
        }
        finally
        {
            held.Dispose();
        }

        await mergeTask.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.True(File.Exists(targetPath));
        Assert.True(File.Exists(upscaledTargetPath));
        Assert.NotEqual(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.NotEqual(upscaledTargetBefore, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.False(File.Exists(upscaledNewPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_WhenAnotherWriterHoldsASourceGate_MergeWaitsForSourceGate()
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
        string sourcePath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        CreateCbz(sourcePath, "01.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "02.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync([sourcePath], ct);
        Task mergeTask;
        try
        {
            mergeTask = coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
            await ChapterArchiveWriteGate
                .WaitForReferencesAtLeastAsync([sourcePath], expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(mergeTask.IsCompleted);
            Assert.False(File.Exists(targetPath));
        }
        finally
        {
            held.Dispose();
        }

        await mergeTask.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_SourceReplacedAfterCopy_RefusesBeforeJournalUpdateBackupPublishAndDb(
        int mutatedSourceIndex
    )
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
        string firstSourcePath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string secondSourcePath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(firstSourcePath, "01.png");
        CreateCbz(secondSourcePath, "02.png");
        CreateCbz(laterPath, "21.png");
        string mutatedSourcePath = mutatedSourceIndex == 0 ? firstSourcePath : secondSourcePath;
        string untouchedSourcePath = mutatedSourceIndex == 0 ? secondSourcePath : firstSourcePath;
        string mutatedPageName = mutatedSourceIndex == 0 ? "01.png" : "02.png";
        byte[] firstBefore = await File.ReadAllBytesAsync(firstSourcePath, ct);
        byte[] secondBefore = await File.ReadAllBytesAsync(secondSourcePath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        byte[] mutatedBefore = mutatedSourceIndex == 0 ? firstBefore : secondBefore;
        byte[] untouchedBefore = mutatedSourceIndex == 0 ? secondBefore : firstBefore;

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterSourceCopyHookForTest(copiedPath =>
            {
                if (
                    hookInvoked
                    || !string.Equals(
                        Path.GetFullPath(copiedPath),
                        Path.GetFullPath(mutatedSourcePath),
                        StringComparison.Ordinal
                    )
                )
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    mutatedSourcePath,
                    (mutatedPageName, "swapped source after copy")
                );
                swappedBytes = File.ReadAllBytes(mutatedSourcePath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEqual(mutatedBefore, swappedBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains("source archive changed after planning", StringComparison.Ordinal)
            && message.Contains("(after copy:", StringComparison.Ordinal)
        );
        Assert.False(File.Exists(targetPath));
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(mutatedSourcePath, ct));
        Assert.Equal(untouchedBefore, await File.ReadAllBytesAsync(untouchedSourcePath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledSourceReplacedAfterCopy_RefusesBeforeJournalUpdateBackupPublishAndDb()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        CreateCbz(upscaledNewPartPath, "new_upscaled.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        byte[] upscaledTargetBefore = await File.ReadAllBytesAsync(upscaledTargetPath, ct);
        byte[] upscaledNewPartBefore = await File.ReadAllBytesAsync(upscaledNewPartPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterSourceCopyHookForTest(copiedPath =>
            {
                if (
                    hookInvoked
                    || !string.Equals(
                        Path.GetFullPath(copiedPath),
                        Path.GetFullPath(upscaledNewPartPath),
                        StringComparison.Ordinal
                    )
                )
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledNewPartPath,
                    ("new_upscaled.png", "swapped upscaled source after copy")
                );
                swappedBytes = File.ReadAllBytes(upscaledNewPartPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEqual(upscaledNewPartBefore, swappedBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled source archive changed after planning",
                StringComparison.Ordinal
            ) && message.Contains("(after copy:", StringComparison.Ordinal)
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(upscaledTargetBefore, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(upscaledNewPartPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_SourceReplacedBeforeFinalRecheck_RefusesBeforeJournalUpdateBackupPublishAndDb()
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
        string sourcePath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string otherPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(sourcePath, "01.png");
        CreateCbz(otherPath, "02.png");
        CreateCbz(laterPath, "21.png");
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);
        byte[] otherBefore = await File.ReadAllBytesAsync(otherPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeJournaledWriter.BeginBeforeFinalSourceRecheckHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    sourcePath,
                    ("01.png", "swapped source before final recheck")
                );
                swappedBytes = File.ReadAllBytes(sourcePath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEqual(sourceBefore, swappedBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains("source archive changed after planning", StringComparison.Ordinal)
            && message.Contains("(before publish:", StringComparison.Ordinal)
        );
        Assert.False(File.Exists(targetPath));
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Equal(otherBefore, await File.ReadAllBytesAsync(otherPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_UpscaledSourceReplacedBeforeFinalRecheck_RefusesBeforeJournalUpdateBackupPublishAndDb()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        CreateCbz(upscaledNewPartPath, "new_upscaled.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        byte[] upscaledTargetBefore = await File.ReadAllBytesAsync(upscaledTargetPath, ct);
        byte[] upscaledNewPartBefore = await File.ReadAllBytesAsync(upscaledNewPartPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeJournaledWriter.BeginBeforeFinalSourceRecheckHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledNewPartPath,
                    ("new_upscaled.png", "swapped upscaled source before final recheck")
                );
                swappedBytes = File.ReadAllBytes(upscaledNewPartPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEqual(upscaledNewPartBefore, swappedBytes);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled source archive changed after planning",
                StringComparison.Ordinal
            ) && message.Contains("(before publish:", StringComparison.Ordinal)
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(upscaledTargetBefore, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(upscaledNewPartPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_NewMergeAbsentUpscaledTargetAppearsAfterWriterPreflight_RefusesBeforeMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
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
            setup.Chapters.AddRange(
                NewChapter("Chapter 20.1.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 20.2.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null)
            );
            await setup.SaveChangesAsync(ct);
        }

        string normalSeriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(normalSeriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string normalPart1 = Path.Combine(normalSeriesDir, "Chapter 20.1.cbz");
        string normalPart2 = Path.Combine(normalSeriesDir, "Chapter 20.2.cbz");
        string normalTarget = Path.Combine(normalSeriesDir, "Chapter 20.cbz");
        string laterPath = Path.Combine(normalSeriesDir, "Chapter 21.cbz");
        string upscaledPart1 = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string upscaledPart2 = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        string upscaledTarget = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(normalPart1, "part1.png");
        CreateCbz(normalPart2, "part2.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledPart1, "upscaled-part1.png");
        CreateCbz(upscaledPart2, "upscaled-part2.png");
        byte[] normalPart1Before = await File.ReadAllBytesAsync(normalPart1, ct);
        byte[] normalPart2Before = await File.ReadAllBytesAsync(normalPart2, ct);
        byte[] upscaledPart1Before = await File.ReadAllBytesAsync(upscaledPart1, ct);
        byte[] upscaledPart2Before = await File.ReadAllBytesAsync(upscaledPart2, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        byte[] appearedUpscaledTarget = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(upscaledTarget, "appeared.png");
                appearedUpscaledTarget = File.ReadAllBytes(upscaledTarget);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEmpty(appearedUpscaledTarget);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive appeared after planning",
                StringComparison.Ordinal
            )
        );
        Assert.False(File.Exists(normalTarget));
        Assert.Equal(normalPart1Before, await File.ReadAllBytesAsync(normalPart1, ct));
        Assert.Equal(normalPart2Before, await File.ReadAllBytesAsync(normalPart2, ct));
        Assert.Equal(upscaledPart1Before, await File.ReadAllBytesAsync(upscaledPart1, ct));
        Assert.Equal(upscaledPart2Before, await File.ReadAllBytesAsync(upscaledPart2, ct));
        Assert.Equal(appearedUpscaledTarget, await File.ReadAllBytesAsync(upscaledTarget, ct));
        Assert.True(File.Exists(laterPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(normalSeriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_NewMergeUpscaledTargetAppearsAfterSnapshot_RefusesBeforeMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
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
            setup.Chapters.AddRange(
                NewChapter("Chapter 20.1.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 20.2.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null)
            );
            await setup.SaveChangesAsync(ct);
        }

        string normalSeriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(normalSeriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string normalPart1 = Path.Combine(normalSeriesDir, "Chapter 20.1.cbz");
        string normalPart2 = Path.Combine(normalSeriesDir, "Chapter 20.2.cbz");
        string normalTarget = Path.Combine(normalSeriesDir, "Chapter 20.cbz");
        string laterPath = Path.Combine(normalSeriesDir, "Chapter 21.cbz");
        string upscaledPart1 = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string upscaledPart2 = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        string upscaledTarget = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(normalPart1, "part1.png");
        CreateCbz(normalPart2, "part2.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledPart1, "upscaled-part1.png");
        CreateCbz(upscaledPart2, "upscaled-part2.png");
        byte[] normalPart1Before = await File.ReadAllBytesAsync(normalPart1, ct);
        byte[] normalPart2Before = await File.ReadAllBytesAsync(normalPart2, ct);
        byte[] upscaledPart1Before = await File.ReadAllBytesAsync(upscaledPart1, ct);
        byte[] upscaledPart2Before = await File.ReadAllBytesAsync(upscaledPart2, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        // The snapshot hook fires right after the writer captured the one immutable
        // upscaled-target snapshot and before the journal, consumed-file enumeration or any
        // build: a target that appears here must be refused against that snapshot instead of
        // being published over.
        bool hookInvoked = false;
        byte[] appearedUpscaledTarget = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterUpscaledSnapshotHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(upscaledTarget, "appeared.png");
                appearedUpscaledTarget = File.ReadAllBytes(upscaledTarget);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEmpty(appearedUpscaledTarget);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive appeared after planning",
                StringComparison.Ordinal
            )
        );
        Assert.False(File.Exists(normalTarget));
        Assert.Equal(normalPart1Before, await File.ReadAllBytesAsync(normalPart1, ct));
        Assert.Equal(normalPart2Before, await File.ReadAllBytesAsync(normalPart2, ct));
        Assert.Equal(upscaledPart1Before, await File.ReadAllBytesAsync(upscaledPart1, ct));
        Assert.Equal(upscaledPart2Before, await File.ReadAllBytesAsync(upscaledPart2, ct));
        Assert.Equal(appearedUpscaledTarget, await File.ReadAllBytesAsync(upscaledTarget, ct));
        Assert.True(File.Exists(laterPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(normalSeriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_NewMergeExistingUpscaledTargetDisappearsAfterSnapshot_RefusesBeforeMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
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
            setup.Chapters.AddRange(
                NewChapter("Chapter 20.1.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 20.2.cbz", manga, isUpscaled: true, profile),
                NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null)
            );
            await setup.SaveChangesAsync(ct);
        }

        string normalSeriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(normalSeriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string normalPart1 = Path.Combine(normalSeriesDir, "Chapter 20.1.cbz");
        string normalPart2 = Path.Combine(normalSeriesDir, "Chapter 20.2.cbz");
        string normalTarget = Path.Combine(normalSeriesDir, "Chapter 20.cbz");
        string laterPath = Path.Combine(normalSeriesDir, "Chapter 21.cbz");
        string upscaledPart1 = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string upscaledPart2 = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        string upscaledTarget = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(normalPart1, "part1.png");
        CreateCbz(normalPart2, "part2.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledPart1, "upscaled-part1.png");
        CreateCbz(upscaledPart2, "upscaled-part2.png");
        // The pre-existing upscaled target is planning-validated, so the writer's preflight
        // treats it as an outdated leftover and downgrades to clear-and-requeue with its
        // validated hash folded into the immutable snapshot.
        CreateCbz(upscaledTarget, "0000.png", "0001.png");
        byte[] normalPart1Before = await File.ReadAllBytesAsync(normalPart1, ct);
        byte[] normalPart2Before = await File.ReadAllBytesAsync(normalPart2, ct);
        byte[] upscaledPart1Before = await File.ReadAllBytesAsync(upscaledPart1, ct);
        byte[] upscaledPart2Before = await File.ReadAllBytesAsync(upscaledPart2, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterUpscaledSnapshotHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                File.Delete(upscaledTarget);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive is missing or is a symbolic link after planning",
                StringComparison.Ordinal
            )
        );
        Assert.False(File.Exists(normalTarget));
        Assert.Equal(normalPart1Before, await File.ReadAllBytesAsync(normalPart1, ct));
        Assert.Equal(normalPart2Before, await File.ReadAllBytesAsync(normalPart2, ct));
        Assert.Equal(upscaledPart1Before, await File.ReadAllBytesAsync(upscaledPart1, ct));
        Assert.Equal(upscaledPart2Before, await File.ReadAllBytesAsync(upscaledPart2, ct));
        Assert.True(File.Exists(laterPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(normalSeriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_ExistingUpscaledTargetChangedAfterSnapshot_RefusesBeforeMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        CreateCbz(upscaledNewPartPath, "new_upscaled.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        byte[] upscaledNewPartBefore = await File.ReadAllBytesAsync(upscaledNewPartPath, ct);
        string upscaledTargetBeforeHash = ContentHash.ComputeSha256Hex(
            await File.ReadAllBytesAsync(upscaledTargetPath, ct)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        // The hook replaces the planning-validated upscaled target with different bytes (same
        // page names) after the immutable snapshot was captured: the post-build verification
        // must compare against the snapshot hash, not a fresh live read of the swapped file.
        bool hookInvoked = false;
        byte[] changedUpscaledTarget = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterUpscaledSnapshotHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledTargetPath,
                    ("0000.png", "changed upscaled page 1"),
                    ("0001.png", "changed upscaled page 2")
                );
                changedUpscaledTarget = File.ReadAllBytes(upscaledTargetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        string changedUpscaledTargetHash = ContentHash.ComputeSha256Hex(changedUpscaledTarget);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                $"upscaled target archive changed after planning (expected pre-hash {upscaledTargetBeforeHash}, actual {changedUpscaledTargetHash})",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(upscaledNewPartBefore, await File.ReadAllBytesAsync(upscaledNewPartPath, ct));
        Assert.Equal(changedUpscaledTarget, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_ClearUpscaledTargetAppearsAfterSnapshot_RefusesBeforeClear()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedMixedUpscaledMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        // The clear plan snapshots the (absent) outdated upscaled target without strict
        // validation; a target that appears after that capture must still be refused before
        // update-phase/backup/publish instead of being published over or cleared.
        bool hookInvoked = false;
        byte[] appearedUpscaledTarget = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterUpscaledSnapshotHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(upscaledTargetPath, "appeared.png");
                appearedUpscaledTarget = File.ReadAllBytes(upscaledTargetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEmpty(appearedUpscaledTarget);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive appeared after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(appearedUpscaledTarget, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        await upscale
            .DidNotReceive()
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.True(target.IsUpscaled);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_ClearUpscaledTargetChangedAfterSnapshot_RefusesBeforeClear()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedMixedUpscaledMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(upscaledTargetPath, "0001.png", "0002.png");
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        // The clear plan captures the outdated target's hash in the immutable snapshot without
        // strict-validating it; a change after that capture must be refused before
        // update-phase/backup/publish (the pre-resolver behaviour cleared over the swap).
        bool hookInvoked = false;
        byte[] changedUpscaledTarget = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterUpscaledSnapshotHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledTargetPath,
                    ("0001.png", "changed upscaled page 1"),
                    ("0002.png", "changed upscaled page 2")
                );
                changedUpscaledTarget = File.ReadAllBytes(upscaledTargetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive changed after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(changedUpscaledTarget, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        await upscale
            .DidNotReceive()
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.True(target.IsUpscaled);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_ClearUpscaledTargetDisappearsAfterSnapshot_RefusesBeforeClear()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedMixedUpscaledMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string staleUpscaledPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(upscaledTargetPath, "0001.png", "0002.png");
        CreateCbz(staleUpscaledPartPath, "stale_upscaled.png");
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        // The clear plan snapshots the outdated target as existing; a disappearance after that
        // capture must be refused before update-phase/backup/publish, and the refusal must not
        // run the post-commit clear that would have consumed and deleted the stale upscaled part.
        bool hookInvoked = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterUpscaledSnapshotHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                File.Delete(upscaledTargetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive is missing or is a symbolic link after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.True(File.Exists(staleUpscaledPartPath));
        await upscale
            .DidNotReceive()
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.True(target.IsUpscaled);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_DowngradeUpscaledTargetChangedAfterSnapshot_RefusesBeforeClear()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        string upscaledTargetBeforeHash = ContentHash.ComputeSha256Hex(
            await File.ReadAllBytesAsync(upscaledTargetPath, ct)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        // The new part's upscaled source is missing, so preflight downgrades to clear-and-requeue
        // and folds the validated target hash into the immutable snapshot; a change after that
        // capture must be refused against the snapshot hash.
        bool hookInvoked = false;
        byte[] changedUpscaledTarget = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterUpscaledSnapshotHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledTargetPath,
                    ("0000.png", "changed downscaled page 1"),
                    ("0001.png", "changed downscaled page 2")
                );
                changedUpscaledTarget = File.ReadAllBytes(upscaledTargetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        string changedUpscaledTargetHash = ContentHash.ComputeSha256Hex(changedUpscaledTarget);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                $"upscaled target archive changed after planning (expected pre-hash {upscaledTargetBeforeHash}, actual {changedUpscaledTargetHash})",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(changedUpscaledTarget, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        await upscale
            .DidNotReceive()
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.True(target.IsUpscaled);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_DowngradeUpscaledTargetAppearsAfterSnapshot_RefusesBeforeClear()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        // Neither the merged upscaled archive nor the new part's upscaled source exists, so
        // preflight downgrades with an absent-target snapshot; a target that appears after that
        // capture must be refused instead of being cleared over.
        bool hookInvoked = false;
        byte[] appearedUpscaledTarget = [];
        using (
            ChapterMergeJournaledWriter.BeginAfterUpscaledSnapshotHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(upscaledTargetPath, "appeared.png");
                appearedUpscaledTarget = File.ReadAllBytes(upscaledTargetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotEmpty(appearedUpscaledTarget);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive appeared after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Equal(appearedUpscaledTarget, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        await upscale
            .DidNotReceive()
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter targetChapter = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.True(targetChapter.IsUpscaled);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_DowngradeUpscaledTargetDisappearsAfterSnapshot_RefusesBeforeClear()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, IChapterMergeUpscaleTaskManager upscale) =
            await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        // The new part's upscaled source is missing, so preflight downgrades with the validated
        // target hash in the immutable snapshot; a disappearance after that capture must be
        // refused before update-phase/backup/publish.
        bool hookInvoked = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterUpscaledSnapshotHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                File.Delete(upscaledTargetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "upscaled target archive is missing or is a symbolic link after planning",
                StringComparison.Ordinal
            )
        );
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        await upscale
            .DidNotReceive()
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        AssertNoTempOrBackupSiblings(upscaledSeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter targetChapter = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.True(targetChapter.IsUpscaled);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(2, info.OriginalParts.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_TrustedPreflightValidation_SkipsRedundantCopyTimePageValidation()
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
        string part1Path = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string part2Path = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(part1Path, "01.png");
        CreateCbz(part2Path, "02.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        ChapterMergeWriterValidationMetrics metrics =
            ChapterMergeJournaledWriter.BeginWriterValidationMetricsScopeForTest(
                out IDisposable metricsScope
            );
        using (metricsScope)
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        // Each source is strictly page-validated exactly once during preflight; the copy-time
        // revalidation is skipped because the trusted preflight hash covers the same bytes.
        Assert.Equal(2, metrics.SourcePageValidationCount);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(part1Path));
        Assert.False(File.Exists(part2Path));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 21.cbz")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_SharedRoleEnumeration_ProbeAndConsumedMatchRolePaths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga) = await SeedAllUpscaledMergedWithNewPartAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string upscaledNewPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(targetPath, "0001.png", "0002.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "later.png");
        CreateCbz(upscaledTargetPath, "0000.png", "0001.png");
        CreateCbz(upscaledNewPartPath, "new_upscaled.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        var probeMetrics = new ChapterMergeProbeMetrics();
        byte[]? journalBytes = null;
        using (ChapterMergeFileProbe.BeginMetricsScope(probeMetrics))
        using (
            ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(request =>
            {
                // The journal is on disk at this point (written before the build); capture it so
                // the consumed-file enumeration can be compared with the probed role paths after
                // the run has cleaned it up.
                journalBytes ??= File.ReadAllBytes(
                    ChapterMergeJournal.GetJournalPath(request.TargetFullPath, request.OperationId)
                );
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        // The build-upscaled merge succeeded: the merged target was published and the new part
        // consumed.
        Assert.True(File.Exists(targetPath));
        Assert.True(File.Exists(upscaledTargetPath));
        Assert.False(File.Exists(newPartPath));
        Assert.True(File.Exists(laterPath));

        // Planning probe: exactly the plan's role paths — member source, upscaled member source,
        // target and upscaled target. The existing merged row is the target itself, so there is
        // no separate target-row source, and the unrelated later chapter is not a role path.
        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal)
            {
                Path.GetFullPath(newPartPath),
                Path.GetFullPath(upscaledNewPartPath),
                Path.GetFullPath(targetPath),
                Path.GetFullPath(upscaledTargetPath),
            },
            probeMetrics.FullProbePaths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal)
        );

        // Consumed enumeration: the same shared roles — the new part is consumed as an
        // OriginalPart and its upscaled source as an UpscaledPart; the upscaled target is
        // published over, not consumed.
        Assert.NotNull(journalBytes);
        ChapterMergeJournalRecord record = JsonSerializer.Deserialize<ChapterMergeJournalRecord>(
            journalBytes,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new JsonStringEnumConverter() },
            }
        )!;
        ChapterMergeJournalConsumedFile consumed = Assert.Single(record.ConsumedFiles);
        Assert.Equal(Path.GetFullPath(newPartPath), Path.GetFullPath(consumed.FullPath));
        Assert.Equal("OriginalPart", consumed.Role);
        Assert.NotNull(record.Upscaled);
        ChapterMergeJournalConsumedFile consumedUpscaled = Assert.Single(
            record.Upscaled.ConsumedFiles
        );
        Assert.Equal(
            Path.GetFullPath(upscaledNewPartPath),
            Path.GetFullPath(consumedUpscaled.FullPath)
        );
        Assert.Equal("UpscaledPart", consumedUpscaled.Role);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_TargetRowSourcePathGate_WaitsUntilReleased()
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
        string targetRowSourcePath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        CreateCbz(targetRowSourcePath, "01.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "02.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        ChapterMergePlan? capturedPlan = null;
        using (
            ChapterMergeCoordinator.BeginBeforeJournaledWriteHookForTest(plan =>
                capturedPlan = plan
            )
        )
        {
            using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [targetRowSourcePath],
                ct
            );
            Task mergeTask = coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
            await ChapterArchiveWriteGate
                .WaitForReferencesAtLeastAsync([targetRowSourcePath], expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(mergeTask.IsCompleted);
            Assert.Null(capturedPlan);
            Assert.False(File.Exists(targetPath));

            held.Dispose();
            await mergeTask.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.NotNull(capturedPlan);
        Assert.Equal(
            Path.GetFullPath(targetRowSourcePath),
            Path.GetFullPath(capturedPlan!.TargetRowSourceFullPath ?? string.Empty)
        );
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(targetRowSourcePath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    private async Task<(Library Library, Manga Manga)> SeedMixedUpscaledMergedAsync(
        CancellationToken ct
    )
    {
        await using ApplicationDbContext setup = await _database.CreateContextAsync(ct);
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
        setup.Libraries.Add(library);
        setup.MangaSeries.Add(manga);
        Chapter merged = NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile);
        Chapter newPart = NewChapter("Chapter 20.3.cbz", manga, isUpscaled: false, null);
        Chapter later = NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null);
        setup.Chapters.AddRange(merged, newPart, later);
        await setup.SaveChangesAsync(ct);
        setup.MergedChapterInfos.Add(
            new MergedChapterInfo
            {
                ChapterId = merged.Id,
                MergedChapterNumber = "20",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                        PageNames = ["0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                        PageNames = ["0002.png"],
                        StartPageIndex = 1,
                        EndPageIndex = 1,
                    },
                ],
            }
        );
        await setup.SaveChangesAsync(ct);
        return (library, manga);
    }

    private async Task<(Library Library, Manga Manga)> SeedAllUpscaledMergedWithNewPartAsync(
        CancellationToken ct
    )
    {
        await using ApplicationDbContext setup = await _database.CreateContextAsync(ct);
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
        setup.Libraries.Add(library);
        setup.MangaSeries.Add(manga);
        Chapter merged = NewChapter("Chapter 20.cbz", manga, isUpscaled: true, profile);
        Chapter newPart = NewChapter("Chapter 20.3.cbz", manga, isUpscaled: true, profile);
        Chapter later = NewChapter("Chapter 21.cbz", manga, isUpscaled: false, null);
        setup.Chapters.AddRange(merged, newPart, later);
        await setup.SaveChangesAsync(ct);
        setup.MergedChapterInfos.Add(
            new MergedChapterInfo
            {
                ChapterId = merged.Id,
                MergedChapterNumber = "20",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                        PageNames = ["0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                        PageNames = ["0002.png"],
                        StartPageIndex = 1,
                        EndPageIndex = 1,
                    },
                ],
            }
        );
        await setup.SaveChangesAsync(ct);
        return (library, manga);
    }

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

    private async Task<(
        Library Library,
        Manga Manga,
        List<Chapter> Chapters
    )> SeedUpscaledBaseInPlaceAsync(ApplicationDbContext context, CancellationToken ct)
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
        foreach (
            (string fileName, bool isUpscaled) in new[]
            {
                ("Chapter 20.cbz", true),
                ("Chapter 20.2.cbz", true),
                ("Chapter 21.cbz", false),
            }
        )
        {
            var chapter = new Chapter
            {
                FileName = fileName,
                RelativePath = Path.Combine("Test Manga", fileName),
                Manga = manga,
                IsUpscaled = isUpscaled,
                UpscalerProfile = isUpscaled ? profile : null,
            };
            chapters.Add(chapter);
            context.Chapters.Add(chapter);
        }

        await context.SaveChangesAsync(ct);
        return (library, manga, chapters);
    }

    private static IFileSystem CreateFailPublishAfterBackupFileSystem(string targetPath)
    {
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem
            .When(f => f.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(call =>
            {
                string source = call.ArgAt<string>(0);
                string destination = call.ArgAt<string>(1);
                if (
                    string.Equals(destination, targetPath, StringComparison.Ordinal)
                    && source.Contains(".merge.", StringComparison.Ordinal)
                )
                {
                    throw new IOException("injected publish failure after backup");
                }

                File.Move(source, destination, call.ArgAt<bool>(2));
            });
        return fileSystem;
    }

    private static void AssertNoTempOrBackupSiblings(string directory)
    {
        Assert.DoesNotContain(Directory.GetFiles(directory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
    }

    private async Task<(
        ChapterMergeCoordinator Coordinator,
        IChapterMergeUpscaleTaskManager Upscale
    )> CreateCoordinatorAsync(
        ApplicationDbContext db,
        IMetadataHandlingService? metadata = null,
        ITaskQueue? taskQueue = null,
        IFileSystem? fileSystem = null,
        ILogger<ChapterMergeCoordinator>? logger = null
    )
    {
        metadata ??= new MetadataHandlingService(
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
        var coordinator = new ChapterMergeCoordinator(
            db,
            merger,
            upscale,
            taskQueue ?? Substitute.For<ITaskQueue>(),
            metadata,
            fileSystem ?? new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            logger ?? NullLogger<ChapterMergeCoordinator>.Instance,
            TestSchedulerFactory.CreateSubstitute()
        );
        await Task.CompletedTask;
        return (coordinator, upscale);
    }

    private static void CreateCbz(string path, params string[] pageNames) =>
        CreateCbzWithPayloads(
            path,
            pageNames.Select(pageName => (pageName, $"page bytes for {pageName}")).ToArray()
        );

    private static void CreateCbzWithPayloads(
        string path,
        params (string Name, string Payload)[] pages
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string pageName, string payload) in pages)
        {
            using Stream stream = archive.CreateEntry(pageName).Open();
            byte[] pageBytes = MergeTestPageFixtures.FromText(pageName, payload);
            stream.Write(pageBytes);
        }
    }

    private sealed class ThrowingSaveContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new IOException("simulated save failure");
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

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
            Messages.Add(
                exception is null
                    ? formatter(state, exception)
                    : $"{formatter(state, exception)} {exception.Message}"
            );
        }
    }
}
