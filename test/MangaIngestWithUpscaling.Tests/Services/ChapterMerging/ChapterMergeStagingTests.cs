using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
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

/// <summary>
///     Pins the two-phase journaled merge: packing/staging runs under the chapter write gate only
///     (no library mutation gate, no journal, backup or target write), and the under-gate publish
///     revalidates every staged input, failing closed with zero target/journal/backup/database or
///     mutation-version change when an input was swapped in the staging window.
/// </summary>
[Collection(JournalCacheTestCollection.Name)]
public class ChapterMergeStagingTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public ChapterMergeStagingTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("merge-staging-").FullName;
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
    public async Task PackingRunsWithLibraryGateUnheld_AndWritesNoJournalOrTargetBeforePublish()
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
        string firstSource = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(firstSource, "01.png");
        CreateCbz(secondSource, "02.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        bool? libraryGateWasFree = null;
        bool? journalAbsentDuringPacking = null;
        bool? targetAbsentDuringPacking = null;
        using (
            ChapterMergeJournaledWriter.BeginAfterSourceCopyHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                // The packing hook runs during staging: the library mutation gate must be free
                // (it is non-reentrant, so a held gate would refuse the batch) and no journal or
                // target may exist yet.
                LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch([
                    _notUpscaledRoot,
                ]);
                libraryGateWasFree = batch is not null;
                batch?.Dispose();
                journalAbsentDuringPacking =
                    ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot).Count == 0;
                targetAbsentDuringPacking = !File.Exists(targetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.True(libraryGateWasFree);
        Assert.True(journalAbsentDuringPacking);
        Assert.True(targetAbsentDuringPacking);

        // The merge itself still succeeded and cleaned up its journal afterwards.
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(firstSource));
        Assert.False(File.Exists(secondSource));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SourceSwappedDuringStaging_RefusesWithZeroTargetJournalBackupDbAndVersionChange()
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
        byte[] otherBefore = await File.ReadAllBytesAsync(otherPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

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
            ChapterMergeJournaledWriter.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    sourcePath,
                    ("01.png", "swapped source during staging window")
                );
                swappedBytes = File.ReadAllBytes(sourcePath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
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
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
        }

        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StagedTempTamperedAfterStaging_RefusesBeforeAnyTargetJournalOrBackupWrite()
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
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        string? stagedTempPath = null;
        using (
            ChapterMergeJournaledWriter.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                stagedTempPath = Directory
                    .GetFiles(seriesDir)
                    .Single(path =>
                        Path.GetFileName(path).Contains(".merge.", StringComparison.Ordinal)
                        && path.EndsWith(".tmp", StringComparison.Ordinal)
                    );
                // Valid archive with the expected page names/count but different bytes: the
                // staged hash must refuse it before any journal, backup or target write.
                CreateCbzWithPayloads(
                    stagedTempPath,
                    ("01.png", "tampered page 1"),
                    ("02.png", "tampered page 2")
                );
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.NotNull(stagedTempPath);
        Assert.Contains(logger.Messages, message =>
            message.Contains("staged temp changed after staging", StringComparison.Ordinal)
        );
        Assert.False(File.Exists(targetPath));
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Equal(otherBefore, await File.ReadAllBytesAsync(otherPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        Assert.False(File.Exists(stagedTempPath));
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
        }

        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TargetSwappedDuringStaging_RefusesWithZeroJournalBackupDbAndVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (_, manga) = await SeedMergedWithNewPartAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string laterPath = Path.Combine(seriesDir, "Chapter 21.cbz");
        CreateCbz(targetPath, "0000.png", "0001.png");
        CreateCbz(newPartPath, "new.png");
        CreateCbz(laterPath, "21.png");
        byte[] newPartBefore = await File.ReadAllBytesAsync(newPartPath, ct);
        byte[] laterBefore = await File.ReadAllBytesAsync(laterPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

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
            ChapterMergeJournaledWriter.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    targetPath,
                    ("0000.png", "swapped target page 0"),
                    ("0001.png", "swapped target page 1")
                );
                swappedBytes = File.ReadAllBytes(targetPath);
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.Contains(logger.Messages, message =>
            message.Contains("target archive changed after planning", StringComparison.Ordinal)
        );
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            MergedChapterInfo info = await verify
                .MergedChapterInfos.Include(m => m.Chapter)
                .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
            Assert.Equal(2, info.OriginalParts.Count);
        }

        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledTargetSwappedDuringStaging_RefusesWithZeroJournalBackupDbAndVersionChange()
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
        byte[] upscaledNewPartBefore = await File.ReadAllBytesAsync(upscaledNewPartPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot, _upscaledRoot]);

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
            ChapterMergeJournaledWriter.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(
                    upscaledTargetPath,
                    ("0000.png", "swapped upscaled page 0"),
                    ("0001.png", "swapped upscaled page 1")
                );
                swappedBytes = File.ReadAllBytes(upscaledTargetPath);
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
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(newPartBefore, await File.ReadAllBytesAsync(newPartPath, ct));
        Assert.Equal(upscaledNewPartBefore, await File.ReadAllBytesAsync(upscaledNewPartPath, ct));
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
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

        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot, _upscaledRoot]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExceptionDuringStaging_ReclaimsStagingTempsAndLeavesTargetAndVersionUntouched()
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
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(sourcePath, "01.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "02.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                throw new InvalidOperationException("injected staging failure");
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.Contains(logger.Messages, message =>
            message.Contains("injected staging failure", StringComparison.Ordinal)
        );
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
        }

        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancellationDuringStaging_ReclaimsStagingTempsAndLeavesTargetAndVersionUntouched()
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
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(sourcePath, "01.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 20.2.cbz"), "02.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "21.png");
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool hookInvoked = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                cancellation.Cancel();
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(
                loaded,
                cancellation.Token
            );
        }

        Assert.True(hookInvoked);
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
        }

        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PrePublishFailureAfterJournalWrite_WithCreatedDirectories_RollsBackAndRemovesCreatedDirectories()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDir = Path.Combine(_notUpscaledRoot, "Source Series");
        string sourcePath = Path.Combine(sourceDir, "Chapter 20.1.cbz");
        CreateCbz(sourcePath, "0001.png");
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);
        string preExistingNormal = Path.Combine(_notUpscaledRoot, "Existing Series");
        Directory.CreateDirectory(preExistingNormal);
        string preExistingNormalFile = Path.Combine(preExistingNormal, "keep.txt");
        await File.WriteAllTextAsync(preExistingNormalFile, "pre-existing-normal", ct);
        string preExistingUpscaled = Path.Combine(_upscaledRoot, "Existing Series");
        Directory.CreateDirectory(preExistingUpscaled);
        string preExistingUpscaledFile = Path.Combine(preExistingUpscaled, "keep.txt");
        await File.WriteAllTextAsync(preExistingUpscaledFile, "pre-existing-upscaled", ct);
        string targetParent = Path.Combine(_notUpscaledRoot, "New Series");
        string targetDir = Path.Combine(targetParent, "Nested");
        string targetPath = Path.Combine(targetDir, "Chapter 20.cbz");
        string upscaledParent = Path.Combine(_upscaledRoot, "New Series");
        string upscaledTargetDir = Path.Combine(upscaledParent, "Nested");
        string targetRelative = Path.Combine("New Series", "Nested", "Chapter 20.cbz");
        string upscaledTargetPath = Path.Combine(_upscaledRoot, targetRelative);

        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [_notUpscaledRoot, _upscaledRoot]
        );
        using LibraryMutationSession session = LibraryMutationSession.Acquire(
            [_notUpscaledRoot, _upscaledRoot],
            index
        );
        ChapterMergeWriteRequest request = CreateWriterRequest(
            _notUpscaledRoot,
            _upscaledRoot,
            session,
            sourcePath,
            targetPath,
            upscaledTargetPath,
            targetRelative
        );

        bool hookInvoked = false;
        bool journalExistedAtHook = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(r =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                journalExistedAtHook = File.Exists(
                    ChapterMergeJournal.GetJournalPath(r.TargetFullPath, r.OperationId)
                );
                throw new IOException("injected pre-publish failure after journal write");
            })
        )
        {
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    ChapterMergeJournaledWriter.WriteAsync(
                        request,
                        new NoOpMetadataService(),
                        NullLogger.Instance,
                        ct
                    )
            );
            Assert.Contains(
                "injected pre-publish failure after journal write",
                error.Message,
                StringComparison.Ordinal
            );
        }

        Assert.True(hookInvoked);
        Assert.True(journalExistedAtHook);
        Assert.False(File.Exists(targetPath));
        Assert.False(Directory.Exists(targetDir));
        Assert.False(Directory.Exists(targetParent));
        Assert.False(Directory.Exists(upscaledTargetDir));
        Assert.False(Directory.Exists(upscaledParent));
        Assert.True(Directory.Exists(preExistingNormal));
        Assert.Equal("pre-existing-normal", await File.ReadAllTextAsync(preExistingNormalFile, ct));
        Assert.True(Directory.Exists(preExistingUpscaled));
        Assert.Equal(
            "pre-existing-upscaled",
            await File.ReadAllTextAsync(preExistingUpscaledFile, ct)
        );
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.True(Directory.Exists(sourceDir));
        Assert.True(Directory.Exists(_notUpscaledRoot));
        Assert.True(Directory.Exists(_upscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PrePublishCancellationAfterJournalWrite_WithCreatedDirectories_RollsBackAndRemovesCreatedDirectories()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDir = Path.Combine(_notUpscaledRoot, "Source Series");
        string sourcePath = Path.Combine(sourceDir, "Chapter 20.1.cbz");
        CreateCbz(sourcePath, "0001.png");
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);
        string preExistingNormal = Path.Combine(_notUpscaledRoot, "Existing Series");
        Directory.CreateDirectory(preExistingNormal);
        string preExistingNormalFile = Path.Combine(preExistingNormal, "keep.txt");
        await File.WriteAllTextAsync(preExistingNormalFile, "pre-existing-normal", ct);
        string targetParent = Path.Combine(_notUpscaledRoot, "New Series");
        string targetDir = Path.Combine(targetParent, "Nested");
        string targetPath = Path.Combine(targetDir, "Chapter 20.cbz");
        string upscaledParent = Path.Combine(_upscaledRoot, "New Series");
        string upscaledTargetDir = Path.Combine(upscaledParent, "Nested");
        string targetRelative = Path.Combine("New Series", "Nested", "Chapter 20.cbz");
        string upscaledTargetPath = Path.Combine(_upscaledRoot, targetRelative);

        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [_notUpscaledRoot, _upscaledRoot]
        );
        using LibraryMutationSession session = LibraryMutationSession.Acquire(
            [_notUpscaledRoot, _upscaledRoot],
            index
        );
        ChapterMergeWriteRequest request = CreateWriterRequest(
            _notUpscaledRoot,
            _upscaledRoot,
            session,
            sourcePath,
            targetPath,
            upscaledTargetPath,
            targetRelative
        );

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool hookInvoked = false;
        bool journalExistedAtHook = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(r =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                journalExistedAtHook = File.Exists(
                    ChapterMergeJournal.GetJournalPath(r.TargetFullPath, r.OperationId)
                );
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            })
        )
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ChapterMergeJournaledWriter.WriteAsync(
                    request,
                    new NoOpMetadataService(),
                    NullLogger.Instance,
                    cancellation.Token
                )
            );
        }

        Assert.True(hookInvoked);
        Assert.True(journalExistedAtHook);
        Assert.False(File.Exists(targetPath));
        Assert.False(Directory.Exists(targetDir));
        Assert.False(Directory.Exists(targetParent));
        Assert.False(Directory.Exists(upscaledTargetDir));
        Assert.False(Directory.Exists(upscaledParent));
        Assert.True(Directory.Exists(preExistingNormal));
        Assert.Equal("pre-existing-normal", await File.ReadAllTextAsync(preExistingNormalFile, ct));
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.True(Directory.Exists(sourceDir));
        Assert.True(Directory.Exists(_notUpscaledRoot));
        Assert.True(Directory.Exists(_upscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FaultAfterJournalWrite_RollsBackJournalAndStagedTemp_ThenRerunMerges()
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
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<ChapterMergeCoordinator>();
        (ChapterMergeCoordinator coordinator, _) = await CreateCoordinatorAsync(db, logger: logger);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        bool hookInvoked = false;
        bool journalExistedAtFault = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(request =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                journalExistedAtFault = File.Exists(
                    ChapterMergeJournal.GetJournalPath(request.TargetFullPath, request.OperationId)
                );
                throw new IOException("injected fault after journal write");
            })
        )
        {
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.True(journalExistedAtFault);
        Assert.Contains(logger.Messages, message =>
            message.Contains("injected fault after journal write", StringComparison.Ordinal)
        );
        // The pre-backup Prepared journal rolled back cleanly: no journal, no backup/temp and the
        // target was never created, so no library mutation version was published.
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Equal(otherBefore, await File.ReadAllBytesAsync(otherPath, ct));
        Assert.Equal(laterBefore, await File.ReadAllBytesAsync(laterPath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrBackupSiblings(seriesDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
        }

        // The journaled attempt reached rollback recovery on the held batch, so it publishes
        // exactly one mutation version advance (the existing one-publication-per-batch contract),
        // and the rerun below publishes one more.
        AssertVersionAdvancedByOne(versionsBefore, [_notUpscaledRoot]);

        await using ApplicationDbContext rerunDb = await _database.CreateContextAsync(ct);
        (ChapterMergeCoordinator rerunCoordinator, _) = await CreateCoordinatorAsync(rerunDb);
        Manga reloaded = await rerunDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await rerunCoordinator.ProcessExistingChapterPartsForMergingAsync(reloaded, ct);

        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.False(File.Exists(otherPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        await using ApplicationDbContext verified = await _database.CreateContextAsync(ct);
        Assert.True(
            await verified.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MissingDestinationDirectories_UnderGateRefusal_RemovesStagedCreatedDirectories()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDir = Path.Combine(_notUpscaledRoot, "Source Series");
        string sourcePath = Path.Combine(sourceDir, "Chapter 20.1.cbz");
        CreateCbz(sourcePath, "0001.png");
        string targetParent = Path.Combine(_notUpscaledRoot, "New Series");
        string targetDir = Path.Combine(targetParent, "Nested");
        string targetPath = Path.Combine(targetDir, "Chapter 20.cbz");
        string upscaledParent = Path.Combine(_upscaledRoot, "New Series");
        string upscaledTargetDir = Path.Combine(upscaledParent, "Nested");
        string targetRelative = Path.Combine("New Series", "Nested", "Chapter 20.cbz");
        string upscaledTargetPath = Path.Combine(_upscaledRoot, targetRelative);

        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [_notUpscaledRoot, _upscaledRoot]
        );
        using LibraryMutationSession session = LibraryMutationSession.Acquire(
            [_notUpscaledRoot, _upscaledRoot],
            index
        );
        ChapterMergeWriteRequest request = CreateWriterRequest(
            _notUpscaledRoot,
            _upscaledRoot,
            session,
            sourcePath,
            targetPath,
            upscaledTargetPath,
            targetRelative
        );

        bool hookInvoked = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbzWithPayloads(sourcePath, ("0001.png", "swapped source page"));
            })
        )
        {
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    ChapterMergeJournaledWriter.WriteAsync(
                        request,
                        new NoOpMetadataService(),
                        NullLogger.Instance,
                        ct
                    )
            );
            Assert.Contains("changed after planning", error.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.False(Directory.Exists(targetDir));
        Assert.False(Directory.Exists(targetParent));
        Assert.False(Directory.Exists(upscaledTargetDir));
        Assert.False(Directory.Exists(upscaledParent));
        Assert.True(Directory.Exists(_notUpscaledRoot));
        Assert.True(Directory.Exists(_upscaledRoot));
        Assert.True(Directory.Exists(sourceDir));
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PostPublishVerifyFailure_RollsBackTargetAndRemovesCreatedEmptyDirectories_PreservingPreExisting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDir = Path.Combine(_notUpscaledRoot, "Source Series");
        string sourcePath = Path.Combine(sourceDir, "Chapter 20.1.cbz");
        CreateCbz(sourcePath, "0001.png");
        string targetParent = Path.Combine(_notUpscaledRoot, "New Series");
        string targetDir = Path.Combine(targetParent, "Nested");
        string targetPath = Path.Combine(targetDir, "Chapter 20.cbz");
        string upscaledParent = Path.Combine(_upscaledRoot, "New Series");
        Directory.CreateDirectory(upscaledParent);
        string preExistingFile = Path.Combine(upscaledParent, "keep.txt");
        await File.WriteAllTextAsync(preExistingFile, "pre-existing", ct);
        string upscaledTargetDir = Path.Combine(upscaledParent, "Nested");
        string targetRelative = Path.Combine("New Series", "Nested", "Chapter 20.cbz");
        string upscaledTargetPath = Path.Combine(_upscaledRoot, targetRelative);
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);

        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [_notUpscaledRoot, _upscaledRoot]
        );
        using LibraryMutationSession session = LibraryMutationSession.Acquire(
            [_notUpscaledRoot, _upscaledRoot],
            index
        );
        ChapterMergeWriteRequest request = CreateWriterRequest(
            _notUpscaledRoot,
            _upscaledRoot,
            session,
            sourcePath,
            targetPath,
            upscaledTargetPath,
            targetRelative
        );

        bool hookInvoked = false;
        bool targetExistedAtHook = false;
        using (
            ChapterMergeJournaledWriter.BeginAfterTargetCommitHookForTest(_ =>
            {
                hookInvoked = true;
                targetExistedAtHook = File.Exists(targetPath);
                throw new IOException("injected post-publish verification failure");
            })
        )
        {
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    ChapterMergeJournaledWriter.WriteAsync(
                        request,
                        new NoOpMetadataService(),
                        NullLogger.Instance,
                        ct
                    )
            );
            Assert.Contains(
                "injected post-publish verification failure",
                error.Message,
                StringComparison.Ordinal
            );
        }

        Assert.True(hookInvoked);
        Assert.True(targetExistedAtHook);
        Assert.False(File.Exists(targetPath));
        Assert.False(Directory.Exists(targetDir));
        Assert.False(Directory.Exists(targetParent));
        Assert.False(Directory.Exists(upscaledTargetDir));
        Assert.True(Directory.Exists(upscaledParent));
        Assert.Equal("pre-existing", await File.ReadAllTextAsync(preExistingFile, ct));
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.True(Directory.Exists(sourceDir));
        Assert.True(Directory.Exists(_notUpscaledRoot));
        Assert.True(Directory.Exists(_upscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MissingDestinationDirectories_SuccessfulPublish_KeepsCreatedDirectoriesAndRecordsThem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDir = Path.Combine(_notUpscaledRoot, "Source Series");
        string sourcePath = Path.Combine(sourceDir, "Chapter 20.1.cbz");
        CreateCbz(sourcePath, "0001.png");
        string targetParent = Path.Combine(_notUpscaledRoot, "New Series");
        string targetDir = Path.Combine(targetParent, "Nested");
        string targetPath = Path.Combine(targetDir, "Chapter 20.cbz");
        string upscaledParent = Path.Combine(_upscaledRoot, "New Series");
        string upscaledTargetDir = Path.Combine(upscaledParent, "Nested");
        string targetRelative = Path.Combine("New Series", "Nested", "Chapter 20.cbz");
        string upscaledTargetPath = Path.Combine(_upscaledRoot, targetRelative);

        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [_notUpscaledRoot, _upscaledRoot]
        );
        using LibraryMutationSession session = LibraryMutationSession.Acquire(
            [_notUpscaledRoot, _upscaledRoot],
            index
        );
        ChapterMergeWriteRequest request = CreateWriterRequest(
            _notUpscaledRoot,
            _upscaledRoot,
            session,
            sourcePath,
            targetPath,
            upscaledTargetPath,
            targetRelative
        );

        ChapterMergeWriteResult result = await ChapterMergeJournaledWriter.WriteAsync(
            request,
            new NoOpMetadataService(),
            NullLogger.Instance,
            ct
        );

        Assert.True(File.Exists(targetPath));
        Assert.True(Directory.Exists(targetDir));
        Assert.True(Directory.Exists(targetParent));
        Assert.True(File.Exists(sourcePath));
        Assert.True(Directory.Exists(_notUpscaledRoot));
        Assert.True(Directory.Exists(_upscaledRoot));
        string journalPath = Assert.Single(
            ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot)
        );
        Assert.Equal(result.JournalPath, journalPath);
        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journalPath, ct);
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
        Assert.NotNull(read.Record!.CreatedDirectories);
        Assert.Contains(
            Path.GetFullPath(targetParent),
            read.Record.CreatedDirectories!.Select(Path.GetFullPath)
        );
        Assert.Contains(
            Path.GetFullPath(targetDir),
            read.Record.CreatedDirectories!.Select(Path.GetFullPath)
        );
        Assert.Contains(
            Path.GetFullPath(upscaledTargetDir),
            read.Record.CreatedDirectories!.Select(Path.GetFullPath)
        );
    }

    private static ChapterMergeWriteRequest CreateWriterRequest(
        string libraryRoot,
        string upscaledRoot,
        LibraryMutationSession session,
        string sourcePath,
        string targetPath,
        string upscaledTargetPath,
        string targetRelative
    )
    {
        string sourceRelative = Path.GetRelativePath(libraryRoot, sourcePath);
        string[] sourcePages = ["0001.png"];
        string[] expectedPages = ["0000.png"];
        var member = new ChapterMergePlannedMember
        {
            Identity = sourceRelative,
            FileName = Path.GetFileName(sourcePath),
            RelativePath = sourceRelative,
            ChapterNumber = "20.1",
            ParsedChapterNumber = 20.1m,
            StartPageIndex = 0,
            EndPageIndex = 0,
            PageNames = sourcePages,
            ResultingPageNames = expectedPages,
        };
        var plannedPart = new OriginalChapterPart
        {
            FileName = Path.GetFileName(sourcePath),
            ChapterNumber = "20.1",
            StartPageIndex = 0,
            EndPageIndex = 0,
            PageNames = sourcePages.ToList(),
        };
        return new ChapterMergeWriteRequest
        {
            Plan = new ChapterMergePlan
            {
                BaseChapterNumber = "20",
                BaseNumber = 20m,
                Action = ChapterMergePlanAction.CreateNewMerge,
                Members = [member],
                NewMembers = [member],
                ResultingOriginalParts = [plannedPart],
                TargetFileName = Path.GetFileName(targetPath),
                TargetRelativePath = targetRelative,
                TargetFullPath = targetPath,
                TargetPreExistsOnDisk = false,
                ExpectedPageCount = 1,
                ExpectedMergedPageNames = expectedPages,
            },
            OperationId = "stagingdirs1",
            LibraryRoot = libraryRoot,
            UpscaledLibraryRoot = upscaledRoot,
            LibraryId = 1,
            MangaId = 2,
            TargetChapterId = 3,
            TargetFullPath = targetPath,
            TargetRelativePath = targetRelative,
            TargetFileName = Path.GetFileName(targetPath),
            TargetMetadata = new ExtractedMetadata("New Series", "Chapter 20", "20"),
            Session = session,
            WriteMetadata = false,
            UpscaledTargetFullPath = upscaledTargetPath,
            UpscaledTargetRelativePath = targetRelative,
        };
    }

    private sealed class NoOpMetadataService : IMetadataHandlingService
    {
        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            Task.CompletedTask;

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            Task.CompletedTask;

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            throw new NotSupportedException();

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => throw new NotSupportedException();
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

    private async Task<(Library Library, Manga Manga)> SeedMergedWithNewPartAsync(
        ApplicationDbContext context,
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
            PrimaryTitle = "Test Manga",
            Library = library,
            MergeChapterParts = true,
        };
        var merged = new Chapter
        {
            FileName = "Chapter 20.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            Manga = manga,
        };
        var newPart = new Chapter
        {
            FileName = "Chapter 20.3.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
            Manga = manga,
        };
        var later = new Chapter
        {
            FileName = "Chapter 21.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
            Manga = manga,
        };
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.Chapters.AddRange(merged, newPart, later);
        await context.SaveChangesAsync(ct);
        context.MergedChapterInfos.Add(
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
        await context.SaveChangesAsync(ct);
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
        var merged = new Chapter
        {
            FileName = "Chapter 20.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };
        var newPart = new Chapter
        {
            FileName = "Chapter 20.3.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
            Manga = manga,
            IsUpscaled = false,
            UpscalerProfile = null,
        };
        var later = new Chapter
        {
            FileName = "Chapter 21.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
            Manga = manga,
            IsUpscaled = false,
            UpscalerProfile = null,
        };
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
        return (library, manga);
    }

    private async Task<(
        ChapterMergeCoordinator Coordinator,
        IChapterMergeUpscaleTaskManager Upscale
    )> CreateCoordinatorAsync(
        ApplicationDbContext db,
        IMetadataHandlingService? metadata = null,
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
            Substitute.For<ITaskQueue>(),
            metadata,
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            logger ?? NullLogger<ChapterMergeCoordinator>.Instance,
            TestSchedulerFactory.CreateSubstitute()
        );
        await Task.CompletedTask;
        return (coordinator, upscale);
    }

    private static void AssertVersionsUnchanged(
        IReadOnlyDictionary<string, long> before,
        string?[] roots
    )
    {
        IReadOnlyDictionary<string, long> after = LibraryArchiveMutationGate.GetMutationVersions(
            roots
        );
        Assert.Equal(before.Count, after.Count);
        foreach ((string key, long version) in before)
        {
            Assert.True(after.ContainsKey(key), $"mutation version key '{key}' disappeared");
            Assert.Equal(version, after[key]);
        }
    }

    private static void AssertVersionAdvancedByOne(
        IReadOnlyDictionary<string, long> before,
        string?[] roots
    )
    {
        IReadOnlyDictionary<string, long> after = LibraryArchiveMutationGate.GetMutationVersions(
            roots
        );
        Assert.Equal(before.Count, after.Count);
        foreach ((string key, long version) in before)
        {
            Assert.True(after.ContainsKey(key), $"mutation version key '{key}' disappeared");
            Assert.Equal(version + 1, after[key]);
        }
    }

    private static void AssertNoTempOrBackupSiblings(string directory)
    {
        Assert.DoesNotContain(Directory.GetFiles(directory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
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
