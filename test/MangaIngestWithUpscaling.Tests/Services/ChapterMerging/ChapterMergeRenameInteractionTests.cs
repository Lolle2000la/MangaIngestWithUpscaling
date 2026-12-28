using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

public class ChapterMergeRenameInteractionTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public ChapterMergeRenameInteractionTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("rename-interaction-").FullName;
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
    public async Task RenameManga_WithPreCommitJournalRollsBackOrphanTargetThenRenameAndMergeWork()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(
                setup,
                "Old Title",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string oldDir = Path.Combine(_notUpscaledRoot, "Old Title");
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.1.cbz"),
            [("a.png", "A"u8.ToArray())],
            "Old Title",
            "20.1"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.2.cbz"),
            [("b.png", "B"u8.ToArray())],
            "Old Title",
            "20.2"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 21.cbz"),
            [("c.png", "C"u8.ToArray())],
            "Old Title",
            "21"
        );
        string orphanTarget = Path.Combine(oldDir, "Chapter 20.cbz");
        byte[] orphanBytes = "orphan-merged-output"u8.ToArray();
        await File.WriteAllBytesAsync(orphanTarget, orphanBytes, ct);
        string orphanHash = ContentHash.ComputeSha256Hex(orphanBytes);
        string journalPath = ChapterMergeJournal.GetJournalPath(orphanTarget, "precommit-rename");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "precommit-rename",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = 1,
                MangaId = manga.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = orphanTarget,
                TargetRelativePath = Path.Combine("Old Title", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = orphanHash,
                Phase = ChapterMergeJournalPhase.Prepared,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        MangaMetadataChanger changer = CreateChanger(db);
        RenameResult result = await changer
            .ChangeMangaTitle(loaded, "New Title", addOldToAlternative: false, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        string newDir = Path.Combine(_notUpscaledRoot, "New Title");
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.2.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 21.cbz")));
        Assert.False(File.Exists(orphanTarget));
        Assert.False(Directory.Exists(oldDir) && Directory.EnumerateFiles(oldDir).Any());
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));

        await using ApplicationDbContext mergeDb = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(mergeDb);
        Manga reloaded = await mergeDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(reloaded, ct);

        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.cbz")));
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.1.cbz")));
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.2.cbz")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameManga_WithCommittedJournalLeftoverRecoversThenRenamesAndExtendsInNewDir()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(
                setup,
                "Old Title",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string oldDir = Path.Combine(_notUpscaledRoot, "Old Title");
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.1.cbz"),
            [("a.png", "A"u8.ToArray())],
            "Old Title",
            "20.1"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.2.cbz"),
            [("b.png", "B"u8.ToArray())],
            "Old Title",
            "20.2"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 21.cbz"),
            [("c.png", "C"u8.ToArray())],
            "Old Title",
            "21"
        );

        await using (ApplicationDbContext mergeDb = await _database.CreateContextAsync(ct))
        {
            ChapterMergeCoordinator coordinator = CreateCoordinator(mergeDb);
            Manga loaded = await mergeDb
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        string mergedPath = Path.Combine(oldDir, "Chapter 20.cbz");
        byte[] mergedBytes = await File.ReadAllBytesAsync(mergedPath, ct);
        Chapter mergedRow;
        MergedChapterInfo info;
        await using (ApplicationDbContext inspect = await _database.CreateContextAsync(ct))
        {
            mergedRow = await inspect
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .SingleAsync(c => c.FileName == "Chapter 20.cbz", ct);
            info = await inspect.MergedChapterInfos.SingleAsync(
                m => m.ChapterId == mergedRow.Id,
                ct
            );
        }

        // Add a later part after the first merge so the rename has to move it and the later merge
        // extends the renamed merged target.
        Chapter newPart;
        await using (ApplicationDbContext addPart = await _database.CreateContextAsync(ct))
        {
            Manga trackedManga = await addPart.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            newPart = new Chapter
            {
                FileName = "Chapter 20.3.cbz",
                RelativePath = Path.Combine("Old Title", "Chapter 20.3.cbz"),
                Manga = trackedManga,
                MangaId = trackedManga.Id,
            };
            addPart.Chapters.Add(newPart);
            await addPart.SaveChangesAsync(ct);
        }

        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.3.cbz"),
            [("p3.png", "P3"u8.ToArray())],
            "Old Title",
            "20.3"
        );

        // Leftover committed journal from the completed merge: verified consumed bytes and backup
        // are cleaned up while the merged target survives; the journal must not be renamed.
        string consumedLeftover = Path.Combine(oldDir, "Chapter 20.1.cbz");
        byte[] consumedBytes = "consumed-leftover"u8.ToArray();
        await File.WriteAllBytesAsync(consumedLeftover, consumedBytes, ct);
        string backupPath = Path.Combine(oldDir, ".miwu-backup-leftover.cbz");
        await File.WriteAllBytesAsync(backupPath, "old-backup"u8.ToArray(), ct);
        string committedOperationId = info.OriginalParts[0].OperationId!;
        string committedJournal = ChapterMergeJournal.GetJournalPath(
            mergedPath,
            committedOperationId
        );
        await ChapterMergeJournal.WriteAsync(
            committedJournal,
            new ChapterMergeJournalRecord
            {
                OperationId = committedOperationId,
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = 1,
                MangaId = manga.Id,
                TargetChapterId = mergedRow.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = mergedPath,
                TargetRelativePath = Path.Combine("Old Title", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(mergedBytes),
                BackupPath = backupPath,
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = consumedLeftover,
                        ContentHash = ContentHash.ComputeSha256Hex(consumedBytes),
                    },
                ],
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        OperationId = info.OriginalParts[0].OperationId,
                    },
                ],
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(ct);
        Manga loadedForRename = await renameDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        MangaMetadataChanger changer = CreateChanger(renameDb);
        RenameResult result = await changer
            .ChangeMangaTitle(loadedForRename, "New Title", addOldToAlternative: false, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        string newDir = Path.Combine(_notUpscaledRoot, "New Title");
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.3.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 21.cbz")));
        Assert.False(File.Exists(consumedLeftover));
        Assert.False(File.Exists(backupPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));

        await using ApplicationDbContext extendDb = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator extendCoordinator = CreateCoordinator(extendDb);
        Manga reloaded = await extendDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await extendCoordinator.ProcessExistingChapterPartsForMergingAsync(reloaded, ct);

        string extendedTarget = Path.Combine(newDir, "Chapter 20.cbz");
        using (ZipArchive archive = ZipFile.OpenRead(extendedTarget))
        {
            Assert.Equal(
                3,
                archive.Entries.Count(e =>
                    !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                )
            );
        }
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.3.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify.Chapters.SingleAsync(c => c.Id == mergedRow.Id, ct);
        Assert.Equal(Path.Combine("New Title", "Chapter 20.cbz"), stored.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameCommitBeforeMergeSession_ExtendsMergedInNewDirAndRevertRestoresThere()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        Chapter seededMergedRow;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = null,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Old Title",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            seededMergedRow = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Old Title", "Chapter 20.cbz"),
                Manga = manga,
            };
            Chapter newPart = new()
            {
                FileName = "Chapter 20.3.cbz",
                RelativePath = Path.Combine("Old Title", "Chapter 20.3.cbz"),
                Manga = manga,
            };
            Chapter later = new()
            {
                FileName = "Chapter 21.cbz",
                RelativePath = Path.Combine("Old Title", "Chapter 21.cbz"),
                Manga = manga,
            };
            setup.Chapters.AddRange(seededMergedRow, newPart, later);
            await setup.SaveChangesAsync(ct);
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
                            Metadata = new ExtractedMetadata("Old Title", "Chapter 20.1", "20.1"),
                            OriginalComicInfoXml =
                                "<ComicInfo><Series>Old Title</Series><Number>20.1</Number></ComicInfo>",
                            PageNames = ["p1.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            OriginalRelativePath = "Old Title/Chapter 20.1.cbz",
                            ContentHash = "hash-20-1",
                            OperationId = "seed-op",
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Old Title", "Chapter 20.2", "20.2"),
                            OriginalComicInfoXml =
                                "<ComicInfo><Series>Old Title</Series><Number>20.2</Number></ComicInfo>",
                            PageNames = ["p2.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                            OriginalRelativePath = "Old Title/Chapter 20.2.cbz",
                            ContentHash = "hash-20-2",
                            OperationId = "seed-op",
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string oldDir = Path.Combine(_notUpscaledRoot, "Old Title");
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.cbz"),
            [("0000.png", "N1"u8.ToArray()), ("0001.png", "N2"u8.ToArray())],
            "Old Title",
            "20"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.3.cbz"),
            [("p3.png", "N3"u8.ToArray())],
            "Old Title",
            "20.3"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 21.cbz"),
            [("p21.png", "N21"u8.ToArray())],
            "Old Title",
            "21"
        );

        List<string> partSnapshot;
        await using (ApplicationDbContext beforeRename = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo beforeInfo = await beforeRename.MergedChapterInfos.SingleAsync(
                m => m.ChapterId == seededMergedRow.Id,
                ct
            );
            partSnapshot = beforeInfo
                .OriginalParts.Select(p =>
                    $"{p.FileName}|{p.ChapterNumber}|{p.ContentHash}|{p.OperationId}|{p.StartPageIndex}|{p.EndPageIndex}"
                )
                .ToList();
        }

        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(ct);
        Manga loadedForRename = await renameDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        MangaMetadataChanger changer = CreateChanger(renameDb);
        RenameResult renameResult = await changer
            .ChangeMangaTitle(loadedForRename, "New Title", addOldToAlternative: false, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, renameResult);
        string newDir = Path.Combine(_notUpscaledRoot, "New Title");
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.3.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 21.cbz")));
        Assert.False(File.Exists(Path.Combine(oldDir, "Chapter 20.cbz")));

        await using (ApplicationDbContext afterRename = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo afterInfo = await afterRename.MergedChapterInfos.SingleAsync(
                m => m.ChapterId == seededMergedRow.Id,
                ct
            );
            List<string> afterSnapshot = afterInfo
                .OriginalParts.Select(p =>
                    $"{p.FileName}|{p.ChapterNumber}|{p.ContentHash}|{p.OperationId}|{p.StartPageIndex}|{p.EndPageIndex}"
                )
                .ToList();
            Assert.Equal(partSnapshot, afterSnapshot);
        }

        await using ApplicationDbContext mergeDb = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(mergeDb);
        Manga loadedForMerge = await mergeDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loadedForMerge, ct);

        string mergedTarget = Path.Combine(newDir, "Chapter 20.cbz");
        Assert.True(File.Exists(mergedTarget));
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.3.cbz")));
        Assert.False(File.Exists(Path.Combine(oldDir, "Chapter 20.cbz")));
        using (ZipArchive archive = ZipFile.OpenRead(mergedTarget))
        {
            Assert.Equal(
                3,
                archive.Entries.Count(e =>
                    !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                )
            );
        }

        await using ApplicationDbContext revertDb = await _database.CreateContextAsync(ct);
        Chapter mergedRow = await revertDb
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.FileName == "Chapter 20.cbz", ct);
        ChapterMergeRevertService revertService = CreateRevertService(revertDb);
        List<Chapter> restored = await revertService.RevertMergedChapterAsync(mergedRow, ct);

        Assert.Equal(3, restored.Count);
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.2.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.3.cbz")));
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.cbz")));
        Assert.False(File.Exists(Path.Combine(oldDir, "Chapter 20.1.cbz")));
        Assert.Equal(
            Path.Combine("New Title", "Chapter 20.1.cbz"),
            restored.Single(c => c.FileName == "Chapter 20.1.cbz").RelativePath
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeStaging_RunsOutsideLibraryGate_RenameWinsAndMergeRefusesWithoutMutation()
    {
        // Staging packs the merged archives under the chapter write gate only, so the library
        // mutation gate is not held while the metadata write blocks: the rename can take the
        // library gate (it still waits on the chapter gate the packing holds), move the part
        // archives to the new title directory and release it before the merge reacquires the
        // gate. The merge must then fail closed on the moved inputs with zero target, journal,
        // backup or database change instead of publishing stale staged bytes; a fresh run under
        // the new title merges normally.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(
                setup,
                "Old Title",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string oldDir = Path.Combine(_notUpscaledRoot, "Old Title");
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.1.cbz"),
            [("a.png", "A"u8.ToArray())],
            "Old Title",
            "20.1"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.2.cbz"),
            [("b.png", "B"u8.ToArray())],
            "Old Title",
            "20.2"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 21.cbz"),
            [("c.png", "C"u8.ToArray())],
            "Old Title",
            "21"
        );

        await using ApplicationDbContext mergeDb = await _database.CreateContextAsync(ct);
        var blockingMetadata = new BlockingMetadataService(
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            )
        );
        ChapterMergeCoordinator coordinator = CreateCoordinator(mergeDb, blockingMetadata);
        Manga mergeManga = await mergeDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        Task mergeTask = coordinator.ProcessExistingChapterPartsForMergingAsync(mergeManga, ct);
        await blockingMetadata.Entered.WaitAsync(TimeSpan.FromSeconds(30), ct);

        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(ct);
        Manga staleRenameManga = await renameDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Contains(staleRenameManga.Chapters, c => c.FileName == "Chapter 20.1.cbz");
        MangaMetadataChanger changer = CreateChanger(renameDb);
        Task<RenameResult> renameTask = changer.ChangeMangaTitle(
            staleRenameManga,
            "New Title",
            addOldToAlternative: false,
            ct
        );

        string blockedPartPath = Path.Combine(oldDir, "Chapter 20.1.cbz");
        await ChapterArchiveWriteGate
            .WaitForReferencesAtLeastAsync([blockedPartPath], expected: 2, ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);
        // Packing holds the chapter write gate for the part archives it reads, so the rename
        // queued behind that gate and cannot have completed while staging is blocked.
        Assert.False(renameTask.IsCompleted);

        blockingMetadata.Release();
        await Task.WhenAll(mergeTask, renameTask).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Equal(RenameResult.Ok, await renameTask);

        string newDir = Path.Combine(_notUpscaledRoot, "New Title");
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.2.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 21.cbz")));
        Assert.False(Directory.Exists(oldDir) && Directory.EnumerateFiles(oldDir).Any());
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(newDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            List<Chapter> rows = await verify
                .Chapters.Where(c => c.MangaId == manga.Id)
                .OrderBy(c => c.FileName)
                .ToListAsync(ct);
            Assert.Equal(
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                rows.Select(r => r.FileName)
            );
            Assert.All(rows, row => Assert.StartsWith("New Title", row.RelativePath));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
            Assert.Equal(
                "New Title",
                (await verify.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct)).PrimaryTitle
            );
        }

        // A fresh run under the new title merges and publishes the merged archive.
        await using ApplicationDbContext rerunDb = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator rerunCoordinator = CreateCoordinator(rerunDb);
        Manga rerunManga = await rerunDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await rerunCoordinator
            .ProcessExistingChapterPartsForMergingAsync(rerunManga, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.cbz")));
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.1.cbz")));
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergePublish_HoldsLibraryGate_RenameStartsDuringPublishWaitsThenMovesFreshMergedRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(
                setup,
                "Old Title",
                ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 21.cbz"],
                ct
            );
        }

        string oldDir = Path.Combine(_notUpscaledRoot, "Old Title");
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.1.cbz"),
            [("a.png", "A"u8.ToArray())],
            "Old Title",
            "20.1"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 20.2.cbz"),
            [("b.png", "B"u8.ToArray())],
            "Old Title",
            "20.2"
        );
        CreateCbz(
            Path.Combine(oldDir, "Chapter 21.cbz"),
            [("c.png", "C"u8.ToArray())],
            "Old Title",
            "21"
        );

        await using ApplicationDbContext mergeDb = await _database.CreateContextAsync(ct);
        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(mergeDb);
        Manga mergeManga = await mergeDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        using var hookEntered = new ManualResetEventSlim();
        using var releasePublish = new ManualResetEventSlim();
        int hookCount = 0;
        Task? mergeTask = null;
        Task<RenameResult>? renameTask = null;
        try
        {
            using (
                ChapterMergeJournaledWriter.BeginBeforeFinalSourceRecheckHookForTest(_ =>
                {
                    if (Interlocked.Increment(ref hookCount) != 1)
                    {
                        return;
                    }

                    // Blocks inside the publish phase after the library mutation session/gate was
                    // acquired and before the journal is written, so a rename starting now must
                    // queue on that gate.
                    hookEntered.Set();
                    releasePublish.Wait(TimeSpan.FromSeconds(30));
                })
            )
            {
                mergeTask = Task.Run(
                    () => coordinator.ProcessExistingChapterPartsForMergingAsync(mergeManga, ct),
                    ct
                );
                Assert.True(hookEntered.Wait(TimeSpan.FromSeconds(30), ct));
                Assert.True(LibraryArchiveMutationGate.IsTracked(_notUpscaledRoot));

                Manga staleRenameManga = await renameDb
                    .MangaSeries.Include(m => m.Library)
                    .Include(m => m.Chapters)
                    .SingleAsync(m => m.Id == manga.Id, ct);
                Assert.Contains(staleRenameManga.Chapters, c => c.FileName == "Chapter 20.1.cbz");
                renameTask = CreateChanger(renameDb)
                    .ChangeMangaTitle(
                        staleRenameManga,
                        "New Title",
                        addOldToAlternative: false,
                        ct
                    );

                await LibraryArchiveMutationGate
                    .WaitForReferencesAtLeastAsync(_notUpscaledRoot, expected: 2, ct)
                    .WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.False(renameTask.IsCompleted);
                Assert.False(
                    Directory.Exists(Path.Combine(_notUpscaledRoot, "New Title"))
                        && Directory
                            .EnumerateFiles(Path.Combine(_notUpscaledRoot, "New Title"))
                            .Any()
                );
                // The rename made no concurrent target or journal write while it queued on the
                // gate the publish phase holds.
                Assert.False(File.Exists(Path.Combine(oldDir, "Chapter 20.cbz")));
                Assert.True(File.Exists(Path.Combine(oldDir, "Chapter 20.1.cbz")));
                Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
            }
        }
        finally
        {
            releasePublish.Set();
        }

        Assert.NotNull(mergeTask);
        Assert.NotNull(renameTask);
        await Task.WhenAll(mergeTask!, renameTask!).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Equal(1, hookCount);
        Assert.Equal(RenameResult.Ok, await renameTask!);

        string newDir = Path.Combine(_notUpscaledRoot, "New Title");
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 20.cbz")));
        Assert.True(File.Exists(Path.Combine(newDir, "Chapter 21.cbz")));
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.1.cbz")));
        Assert.False(File.Exists(Path.Combine(newDir, "Chapter 20.2.cbz")));
        Assert.False(Directory.Exists(oldDir) && Directory.EnumerateFiles(oldDir).Any());
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(newDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id)
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        Assert.Equal(["Chapter 20.cbz", "Chapter 21.cbz"], rows.Select(r => r.FileName));
        Assert.All(rows, row => Assert.StartsWith("New Title", row.RelativePath));
        Assert.Equal(
            "New Title",
            (await verify.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct)).PrimaryTitle
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StaleTitleVsRowPath_ExtendUsesStoredDir_NewMergeUsesEscapedTitle()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga extendManga;
        Manga newMergeManga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = null,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            extendManga = new Manga
            {
                PrimaryTitle = "Title/With/Slash",
                Library = library,
                MergeChapterParts = true,
            };
            newMergeManga = new Manga
            {
                PrimaryTitle = "Other/Stale/Title",
                Library = library,
                MergeChapterParts = true,
            };
            setup.MangaSeries.AddRange(extendManga, newMergeManga);
            Chapter merged = new()
            {
                FileName = "Chapter 20.cbz",
                RelativePath = "Custom Stored Dir/Chapter 20.cbz",
                Manga = extendManga,
            };
            Chapter part3 = new()
            {
                FileName = "Chapter 20.3.cbz",
                RelativePath = "Custom Stored Dir/Chapter 20.3.cbz",
                Manga = extendManga,
            };
            Chapter later = new()
            {
                FileName = "Chapter 21.cbz",
                RelativePath = "Custom Stored Dir/Chapter 21.cbz",
                Manga = extendManga,
            };
            setup.Chapters.AddRange(merged, part3, later);
            Chapter newPart1 = new()
            {
                FileName = "Chapter 30.1.cbz",
                RelativePath = "Raw Stored/Chapter 30.1.cbz",
                Manga = newMergeManga,
            };
            Chapter newPart2 = new()
            {
                FileName = "Chapter 30.2.cbz",
                RelativePath = "Raw Stored/Chapter 30.2.cbz",
                Manga = newMergeManga,
            };
            Chapter newLater = new()
            {
                FileName = "Chapter 31.cbz",
                RelativePath = "Raw Stored/Chapter 31.cbz",
                Manga = newMergeManga,
            };
            setup.Chapters.AddRange(newPart1, newPart2, newLater);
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
                            Metadata = new ExtractedMetadata(
                                "Title/With/Slash",
                                "Chapter 20.1",
                                "20.1"
                            ),
                            PageNames = ["0000.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata(
                                "Title/With/Slash",
                                "Chapter 20.2",
                                "20.2"
                            ),
                            PageNames = ["0001.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string storedDir = Path.Combine(_notUpscaledRoot, "Custom Stored Dir");
        CreateCbz(
            Path.Combine(storedDir, "Chapter 20.cbz"),
            [("0000.png", "A"u8.ToArray()), ("0001.png", "B"u8.ToArray())],
            "Title/With/Slash",
            "20"
        );
        CreateCbz(
            Path.Combine(storedDir, "Chapter 20.3.cbz"),
            [("p3.png", "C"u8.ToArray())],
            "Title/With/Slash",
            "20.3"
        );
        CreateCbz(
            Path.Combine(storedDir, "Chapter 21.cbz"),
            [("p21.png", "D"u8.ToArray())],
            "Title/With/Slash",
            "21"
        );
        string rawStoredDir = Path.Combine(_notUpscaledRoot, "Raw Stored");
        CreateCbz(
            Path.Combine(rawStoredDir, "Chapter 30.1.cbz"),
            [("s1.png", "E"u8.ToArray())],
            "Other/Stale/Title",
            "30.1"
        );
        CreateCbz(
            Path.Combine(rawStoredDir, "Chapter 30.2.cbz"),
            [("s2.png", "F"u8.ToArray())],
            "Other/Stale/Title",
            "30.2"
        );
        CreateCbz(
            Path.Combine(rawStoredDir, "Chapter 31.cbz"),
            [("s3.png", "G"u8.ToArray())],
            "Other/Stale/Title",
            "31"
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loadedExtend = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == extendManga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loadedExtend, ct);

        Assert.True(File.Exists(Path.Combine(storedDir, "Chapter 20.cbz")));
        Assert.False(File.Exists(Path.Combine(storedDir, "Chapter 20.3.cbz")));
        Assert.False(
            Directory.Exists(
                Path.Combine(_notUpscaledRoot, PathEscaper.EscapeDirectoryName("Title/With/Slash"))
            )
        );

        Manga loadedNew = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == newMergeManga.Id, ct);
        await coordinator.ProcessExistingChapterPartsForMergingAsync(loadedNew, ct);

        Assert.True(File.Exists(Path.Combine(rawStoredDir, "Chapter 30.cbz")));
        Assert.False(File.Exists(Path.Combine(rawStoredDir, "Chapter 30.1.cbz")));
        Assert.False(Directory.Exists(Path.Combine(_notUpscaledRoot, "Other")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter newMergedRow = await verify
            .Chapters.Include(c => c.Manga)
            .SingleAsync(c => c.MangaId == newMergeManga.Id && c.FileName == "Chapter 30.cbz", ct);
        Assert.Equal(Path.Combine("Raw Stored", "Chapter 30.cbz"), newMergedRow.RelativePath);

        // A merge plan with no existing target row derives its target from the canonical escaped
        // current title, never a raw slash-containing directory.
        ChapterMergePlanResult escapedPlanResult = ChapterMergePlanner.CreatePlan(
            new ChapterMergeSnapshot
            {
                PrimaryTitle = "Other/Stale/Title",
                LibraryRoot = _notUpscaledRoot,
                IngestCandidates =
                [
                    ChapterMergeChapter.FromFoundChapter(
                        new FoundChapter(
                            "Chapter 40.1.cbz",
                            "Chapter 40.1.cbz",
                            ChapterStorageType.Cbz,
                            new ExtractedMetadata("Other/Stale/Title", null, "40.1")
                        )
                    ),
                    ChapterMergeChapter.FromFoundChapter(
                        new FoundChapter(
                            "Chapter 40.2.cbz",
                            "Chapter 40.2.cbz",
                            ChapterStorageType.Cbz,
                            new ExtractedMetadata("Other/Stale/Title", null, "40.2")
                        )
                    ),
                ],
            },
            new ChapterMergeOptions
            {
                IncludeLatestChapters = true,
                ValidateExistingPageMetadata = false,
            }
        );
        ChapterMergePlan escapedPlan = Assert.Single(escapedPlanResult.Plans, plan =>
            plan.BaseChapterNumber == "40"
        );
        Assert.Equal(
            ChapterArchivePath.Relative("Other/Stale/Title", "Chapter 40.cbz"),
            escapedPlan.TargetRelativePath
        );
        Assert.StartsWith(
            PathEscaper.EscapeDirectoryName("Other/Stale/Title"),
            escapedPlan.TargetRelativePath,
            StringComparison.Ordinal
        );

        Assert.False(
            ChapterArchivePath.TryResolveForMutation(
                _notUpscaledRoot,
                "../escape/Chapter 5.cbz",
                out _,
                out _
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenamePreflight_WithRecoverableOrphanTargetSucceedsAfterRecovery_UnrelatedConflictRefusesUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(setup, "Old Title", ["Chapter 5.cbz"], ct);
        }

        string oldDir = Path.Combine(_notUpscaledRoot, "Old Title");
        CreateCbz(
            Path.Combine(oldDir, "Chapter 5.cbz"),
            [("a.png", "SOURCE"u8.ToArray())],
            "Old Title",
            "5"
        );
        string newDir = Path.Combine(_notUpscaledRoot, "New Title");
        Directory.CreateDirectory(newDir);
        string orphanTarget = Path.Combine(newDir, "Chapter 5.cbz");
        byte[] orphanBytes = "recoverable-orphan"u8.ToArray();
        await File.WriteAllBytesAsync(orphanTarget, orphanBytes, ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(orphanTarget, "orphan-preflight");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "orphan-preflight",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = 1,
                MangaId = manga.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = orphanTarget,
                TargetRelativePath = Path.Combine("New Title", "Chapter 5.cbz"),
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(orphanBytes),
                Phase = ChapterMergeJournalPhase.Prepared,
            },
            ct
        );

        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Manga loaded = await db
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            MangaMetadataChanger changer = CreateChanger(db);
            RenameResult result = await changer
                .ChangeMangaTitle(loaded, "New Title", addOldToAlternative: false, ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.Equal(RenameResult.Ok, result);
        }

        Assert.True(File.Exists(orphanTarget));
        Assert.Equal(
            "SOURCE"u8.ToArray(),
            MergeTestPageFixtures.ReadPayload(ReadPageBytes(orphanTarget, "a.png"))
        );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));

        // Unrelated orphan conflict without a journal refuses the rename untouched.
        Manga conflictManga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, conflictManga, _) = await SeedAsync(
                setup,
                "Conflict Source",
                ["Chapter 7.cbz"],
                ct
            );
        }

        string conflictOldDir = Path.Combine(_notUpscaledRoot, "Conflict Source");
        CreateCbz(
            Path.Combine(conflictOldDir, "Chapter 7.cbz"),
            [("s.png", "KEEP"u8.ToArray())],
            "Conflict Source",
            "7"
        );
        string conflictNewDir = Path.Combine(_notUpscaledRoot, "Conflict Target");
        Directory.CreateDirectory(conflictNewDir);
        string unrelatedConflict = Path.Combine(conflictNewDir, "Chapter 7.cbz");
        byte[] unrelatedBytes = "unrelated"u8.ToArray();
        await File.WriteAllBytesAsync(unrelatedConflict, unrelatedBytes, ct);

        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Manga loaded = await db
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == conflictManga.Id, ct);
            MangaMetadataChanger changer = CreateChanger(db);
            RenameResult result = await changer
                .ChangeMangaTitle(loaded, "Conflict Target", addOldToAlternative: false, ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.Equal(RenameResult.Cancelled, result);
        }

        Assert.True(File.Exists(Path.Combine(conflictOldDir, "Chapter 7.cbz")));
        Assert.Equal(unrelatedBytes, await File.ReadAllBytesAsync(unrelatedConflict, ct));
        Assert.False(File.Exists(Path.Combine(conflictNewDir, "Chapter 7.1.cbz")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WithUnrelatedDeepJournal_DoesNotWalkOrRecoverIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(setup, "Old Title", ["Chapter 5.cbz"], ct);
        }

        string oldDir = Path.Combine(_notUpscaledRoot, "Old Title");
        CreateCbz(
            Path.Combine(oldDir, "Chapter 5.cbz"),
            [("a.png", "A"u8.ToArray())],
            "Old Title",
            "5"
        );
        string unrelatedTarget = Path.Combine(
            _notUpscaledRoot,
            "Unrelated",
            "Deep",
            "Nested",
            "Chapter 99.cbz"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(unrelatedTarget)!);
        byte[] unrelatedBytes = "unrelated-target-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(unrelatedTarget, unrelatedBytes, ct);
        string unrelatedJournal = await WritePrecommitJournalAsync(
            unrelatedTarget,
            Path.Combine("Unrelated", "Deep", "Nested", "Chapter 99.cbz"),
            "unrelateddeep",
            manga.Id,
            unrelatedBytes,
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        MangaMetadataChanger changer = CreateChanger(db);
        RenameResult result = await changer
            .ChangeMangaTitle(loaded, "New Title", addOldToAlternative: false, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        Assert.True(File.Exists(Path.Combine(_notUpscaledRoot, "New Title", "Chapter 5.cbz")));
        Assert.True(File.Exists(unrelatedJournal));
        Assert.Equal(unrelatedBytes, await File.ReadAllBytesAsync(unrelatedTarget, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WithUnrelatedDeepJournal_DoesNotWalkOrRecoverIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(setup, "Test Title", ["Chapter 1.cbz"], ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Title");
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 1.cbz"),
            [("a.png", "A"u8.ToArray())],
            "Test Title",
            "1"
        );
        string unrelatedTarget = Path.Combine(
            _notUpscaledRoot,
            "Unrelated",
            "Deep",
            "Nested",
            "Chapter 99.cbz"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(unrelatedTarget)!);
        byte[] unrelatedBytes = "unrelated-target-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(unrelatedTarget, unrelatedBytes, ct);
        string unrelatedJournal = await WritePrecommitJournalAsync(
            unrelatedTarget,
            Path.Combine("Unrelated", "Deep", "Nested", "Chapter 99.cbz"),
            "unrelatedrenamedeep",
            manga.Id,
            unrelatedBytes,
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        MangaMetadataChanger changer = CreateChanger(db);
        ChapterRenameResult result = await changer
            .RenameChapterFileAsync(chapter, "Chapter 2.cbz", ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(result.Succeeded, result.Reason);
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 2.cbz")));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.True(File.Exists(unrelatedJournal));
        Assert.Equal(unrelatedBytes, await File.ReadAllBytesAsync(unrelatedTarget, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WithRelevantJournalInSeriesDir_RecoversBeforeRename()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga, _) = await SeedAsync(setup, "Test Title", ["Chapter 1.cbz"], ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Title");
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 1.cbz"),
            [("a.png", "A"u8.ToArray())],
            "Test Title",
            "1"
        );
        string recoverableTarget = Path.Combine(seriesDir, "Chapter 9.cbz");
        byte[] recoverableBytes = "orphan-merged-target"u8.ToArray();
        await File.WriteAllBytesAsync(recoverableTarget, recoverableBytes, ct);
        string journal = await WritePrecommitJournalAsync(
            recoverableTarget,
            Path.Combine("Test Title", "Chapter 9.cbz"),
            "relevantrename",
            manga.Id,
            recoverableBytes,
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        MangaMetadataChanger changer = CreateChanger(db);
        ChapterRenameResult result = await changer
            .RenameChapterFileAsync(chapter, "Chapter 2.cbz", ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(result.Succeeded, result.Reason);
        Assert.False(File.Exists(journal));
        Assert.False(File.Exists(recoverableTarget));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 2.cbz")));
    }

    private async Task<string> WritePrecommitJournalAsync(
        string targetPath,
        string targetRelativePath,
        string operationId,
        int mangaId,
        byte[] targetBytes,
        CancellationToken ct
    )
    {
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, operationId);
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = operationId,
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = 1,
                MangaId = mangaId,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = targetRelativePath,
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(targetBytes),
                Phase = ChapterMergeJournalPhase.Prepared,
            },
            ct
        );
        return journalPath;
    }

    private static byte[] ReadPageBytes(string archivePath, string entryName)
    {
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        ZipArchiveEntry entry = archive.GetEntry(entryName)!;
        using Stream stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void CreateCbz(
        string path,
        IReadOnlyList<(string Name, byte[] Bytes)> pages,
        string series,
        string number
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        ZipArchiveEntry comicEntry = archive.CreateEntry("ComicInfo.xml");
        using (Stream comicStream = comicEntry.Open())
        {
            string xml =
                $"<ComicInfo><Series>{series}</Series><Number>{number}</Number><Title>Chapter {number}</Title></ComicInfo>";
            byte[] bytes = Encoding.UTF8.GetBytes(xml);
            comicStream.Write(bytes, 0, bytes.Length);
        }

        foreach ((string name, byte[] bytes) in pages)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream pageStream = entry.Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(name, bytes);
            pageStream.Write(pageBytes, 0, pageBytes.Length);
        }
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
            Name = "Library " + title,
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

    private static MangaMetadataChanger CreateChanger(ApplicationDbContext db)
    {
        var metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        return new MangaMetadataChanger(
            metadata,
            db,
            Substitute.For<IDialogService>(),
            NullLogger<MangaMetadataChanger>.Instance,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
    }

    private static ChapterMergeCoordinator CreateCoordinator(
        ApplicationDbContext db,
        IMetadataHandlingService? metadata = null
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

    private static ChapterMergeRevertService CreateRevertService(ApplicationDbContext db)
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
            Substitute.For<IUpscalerJsonHandlingService>(),
            Substitute.For<ITaskQueue>(),
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            NullLogger<ChapterMergeRevertService>.Instance,
            TestSchedulerFactory.CreateSubstitute()
        );
    }

    private sealed class BlockingMetadataService(IMetadataHandlingService inner)
        : IMetadataHandlingService
    {
        private readonly TaskCompletionSource _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _blocked;

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public async Task WriteComicInfoAsync(string file, ExtractedMetadata metadata)
        {
            if (
                Interlocked.Exchange(ref _blocked, 1) == 0
                && file.EndsWith(".tmp", StringComparison.Ordinal)
            )
            {
                _entered.TrySetResult();
                await _release.Task;
            }

            await inner.WriteComicInfoAsync(file, metadata);
        }

        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            inner.GetSeriesAndTitleFromComicInfoAsync(file);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            inner.ReadComicInfoAsync(file);

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(archive, metadata);

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);
    }
}
