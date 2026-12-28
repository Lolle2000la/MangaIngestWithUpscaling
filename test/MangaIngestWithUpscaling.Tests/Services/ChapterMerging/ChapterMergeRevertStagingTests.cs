using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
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
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins the two-phase journaled revert: packing restored part archives runs under the chapter
///     gate only (no library mutation gate, no journal, backup or target write), and the under-gate
///     publish revalidates the protected-original snapshot, merged archive, read hashes, outputs and
///     upscaled snapshots before marking the mutation and publishing the staged parts.
/// </summary>
public class ChapterMergeRevertStagingTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public ChapterMergeRevertStagingTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("revert-staging-").FullName;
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
        (_, _, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        long versionBefore = MutationGateTestSupport.Version(_notUpscaledRoot);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        bool? libraryGateWasFree = null;
        bool? journalAbsentDuringPacking = null;
        bool? outputsAbsentDuringPacking = null;
        bool? stagedTempsExistedDuringPacking = null;
        using (
            ChapterMergeRevertService.BeginAfterStagingHookForTest(context =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                using LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch([
                    _notUpscaledRoot,
                ]);
                libraryGateWasFree = batch is not null;
                journalAbsentDuringPacking =
                    ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot).Count == 0;
                outputsAbsentDuringPacking = !File.Exists(restored1) && !File.Exists(restored2);
                stagedTempsExistedDuringPacking =
                    context.StagedTempPaths.Count == 2 && context.StagedTempPaths.All(File.Exists);
            })
        )
        {
            await service.RevertMergedChapterAsync(loaded, ct);
        }

        Assert.True(hookInvoked);
        Assert.True(libraryGateWasFree);
        Assert.True(journalAbsentDuringPacking);
        Assert.True(outputsAbsentDuringPacking);
        Assert.True(stagedTempsExistedDuringPacking);
        Assert.True(File.Exists(restored1));
        Assert.True(File.Exists(restored2));
        Assert.False(File.Exists(mergedPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement([_notUpscaledRoot]),
            MutationGateTestSupport.Version(_notUpscaledRoot)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(
            ["Chapter 20.1.cbz", "Chapter 20.2.cbz"],
            await verify
                .Chapters.Where(c => c.MangaId == chapter.MangaId)
                .OrderBy(c => c.FileName)
                .Select(c => c.FileName)
                .ToListAsync(ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergedArchiveSwappedDuringStaging_RefusesWithZeroJournalBackupDbAndVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library _, Manga _, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeRevertService.BeginAfterStagingHookForTest(context =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(
                    context.MergedArchivePath,
                    ("0000.png", Encoding.UTF8.GetBytes("swapped source page 0")),
                    ("0001.png", Encoding.UTF8.GetBytes("swapped source page 1"))
                );
                swappedBytes = File.ReadAllBytes(context.MergedArchivePath);
            })
        )
        {
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
            Assert.Contains("changed after staging", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(restored1));
        Assert.False(File.Exists(restored2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == chapter.MangaId, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoredOutputAppearedDuringStaging_RefusesWithZeroJournalBackupDbAndVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library _, Manga _, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        byte[] intruderBytes = Encoding.UTF8.GetBytes("appeared restored output");
        using (
            ChapterMergeRevertService.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                File.WriteAllBytes(restored1, intruderBytes);
            })
        )
        {
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
            Assert.Contains("changed after staging", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Equal(intruderBytes, await File.ReadAllBytesAsync(restored1, ct));
        Assert.False(File.Exists(restored2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir, allowFile: restored1);
        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == chapter.MangaId, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledMergedArchiveSwappedDuringStaging_RefusesWithZeroJournalBackupDbAndVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library _, Manga _, Chapter chapter) = await SeedMergedAsync(ct, upscaled: true);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string upscaledMergedPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("normal page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("normal page-1"))
        );
        CreateCbz(
            upscaledMergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("upscaled page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("upscaled page-1"))
        );
        byte[] normalBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot, _upscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterMergeRevertService.BeginAfterStagingHookForTest(context =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                Assert.NotNull(context.UpscaledMergedArchivePath);
                CreateCbz(
                    context.UpscaledMergedArchivePath!,
                    ("0000.png", Encoding.UTF8.GetBytes("swapped upscaled page 0")),
                    ("0001.png", Encoding.UTF8.GetBytes("swapped upscaled page 1"))
                );
                swappedBytes = File.ReadAllBytes(context.UpscaledMergedArchivePath!);
            })
        )
        {
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
            Assert.Contains("upscaled", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("changed after staging", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(normalBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(upscaledMergedPath, ct));
        foreach (string part in new[] { "Chapter 20.1.cbz", "Chapter 20.2.cbz" })
        {
            Assert.False(File.Exists(Path.Combine(seriesDir, part)));
            Assert.False(File.Exists(Path.Combine(upscaledSeriesDir, part)));
        }

        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        AssertNoTempOrStagingEntries(upscaledSeriesDir);
        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot, _upscaledRoot]);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == chapter.MangaId, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StagedTempTamperedDuringStaging_RefusesWithZeroJournalBackupDbAndVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library _, Manga _, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        using (
            ChapterMergeRevertService.BeginAfterStagingHookForTest(context =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                File.WriteAllBytes(context.StagedTempPaths[0], Encoding.UTF8.GetBytes("tampered"));
            })
        )
        {
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
            Assert.Contains("staged restored part", ex.Message, StringComparison.Ordinal);
            Assert.Contains("changed after staging", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(restored1));
        Assert.False(File.Exists(restored2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == chapter.MangaId, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancellationDuringStaging_ReclaimsStagingTempsAndLeavesTargetAndVersionUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library _, Manga _, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool hookInvoked = false;
        using (
            ChapterMergeRevertService.BeginAfterStagingHookForTest(_ =>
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
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.RevertMergedChapterAsync(loaded, cancellation.Token)
            );
        }

        Assert.True(hookInvoked);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(restored1));
        Assert.False(File.Exists(restored2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == chapter.MangaId, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExceptionDuringStaging_ReclaimsStagingTempsAndLeavesTargetAndVersionUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library _, Manga _, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        using (
            ChapterMergeRevertService.BeginAfterStagingHookForTest(_ =>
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
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
            Assert.Contains("injected staging failure", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(restored1));
        Assert.False(File.Exists(restored2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == chapter.MangaId, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FaultAfterJournalWrite_RollsBackJournalAndStagedTemps_ThenRerunReverts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        long versionBefore = MutationGateTestSupport.Version(_notUpscaledRoot);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        bool journalExistedAtFault = false;
        using (
            ChapterMergeRevertService.BeginAfterJournalWriteHookForTest(journalPath =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                journalExistedAtFault = File.Exists(journalPath);
                throw new IOException("injected journal fault");
            })
        )
        {
            IOException ex = await Assert.ThrowsAsync<IOException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
            Assert.Contains("injected journal fault", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.True(journalExistedAtFault);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(restored1));
        Assert.False(File.Exists(restored2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.True(
                await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct)
            );
        }

        // The journaled attempt started the mutation on the held batch, so rollback publishes one
        // mutation version; the rerun below publishes one more.
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement([_notUpscaledRoot]),
            MutationGateTestSupport.Version(_notUpscaledRoot)
        );

        await using ApplicationDbContext rerunDb = await _database.CreateContextAsync(ct);
        Chapter reloaded = await LoadChapterAsync(rerunDb, chapter.Id, ct);
        ChapterMergeRevertService rerunService = CreateService(rerunDb);
        List<Chapter> restored = await rerunService.RevertMergedChapterAsync(reloaded, ct);

        Assert.Equal(2, restored.Count);
        Assert.True(File.Exists(restored1));
        Assert.True(File.Exists(restored2));
        Assert.False(File.Exists(mergedPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Equal(
            versionBefore
                + (2 * ChapterMergeMutationTestSupport.VersionIncrement([_notUpscaledRoot])),
            MutationGateTestSupport.Version(_notUpscaledRoot)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FaultAfterPublish_RollsBackPublishedPartsAndJournal_ThenRerunReverts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        long versionBefore = MutationGateTestSupport.Version(_notUpscaledRoot);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        bool partsWerePublishedAtFault = false;
        using (
            ChapterMergeRevertService.BeginAfterPublishHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                partsWerePublishedAtFault = File.Exists(restored1) && File.Exists(restored2);
                throw new IOException("injected publish fault");
            })
        )
        {
            IOException ex = await Assert.ThrowsAsync<IOException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
            Assert.Contains("injected publish fault", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.True(partsWerePublishedAtFault);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(restored1));
        Assert.False(File.Exists(restored2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.True(
                await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct)
            );
        }

        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement([_notUpscaledRoot]),
            MutationGateTestSupport.Version(_notUpscaledRoot)
        );

        await using ApplicationDbContext rerunDb = await _database.CreateContextAsync(ct);
        Chapter reloaded = await LoadChapterAsync(rerunDb, chapter.Id, ct);
        ChapterMergeRevertService rerunService = CreateService(rerunDb);
        List<Chapter> restored = await rerunService.RevertMergedChapterAsync(reloaded, ct);
        Assert.Equal(2, restored.Count);
        Assert.True(File.Exists(restored1));
        Assert.True(File.Exists(restored2));
        Assert.False(File.Exists(mergedPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task BaseInPlaceFaultAfterPublish_RestoresMergedArchiveBackupAndRemovesRestoredParts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMergedAsync(ct, baseInPlace: true);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPart = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("base-page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("base-page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        bool backupExistedAtFault = false;
        using (
            ChapterMergeRevertService.BeginAfterPublishHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                backupExistedAtFault = Directory
                    .GetFiles(seriesDir)
                    .Any(path =>
                        Path.GetFileName(path)
                            .StartsWith(
                                TempSiblingPath.BackupSafetyPrefix,
                                StringComparison.Ordinal
                            )
                    );
                throw new IOException("injected base-in-place publish fault");
            })
        )
        {
            await Assert.ThrowsAsync<IOException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
        }

        Assert.True(hookInvoked);
        Assert.True(backupExistedAtFault);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(restoredPart));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StagingRestoreFailure_RemovesEmptyCreatedStagingDirectoryAndPreservesSeriesDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, _, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        string? observedStagingDirectory = null;
        IChapterPartMerger fakeMerger = Substitute.For<IChapterPartMerger>();
        fakeMerger
            .RestoreChapterPartsAsync(
                Arg.Any<string>(),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<List<FoundChapter>>>(call =>
            {
                observedStagingDirectory = call.ArgAt<string>(2);
                Assert.True(Directory.Exists(observedStagingDirectory));
                return Task.FromException<List<FoundChapter>>(
                    new InvalidOperationException("injected restore staging failure")
                );
            });
        ChapterMergeRevertService service = CreateService(db, fakeMerger);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevertMergedChapterAsync(loaded, ct)
        );
        Assert.Equal("injected restore staging failure", error.Message);
        Assert.NotNull(observedStagingDirectory);
        Assert.True(Directory.Exists(seriesDir));
        Assert.True(Directory.Exists(_notUpscaledRoot));
        Assert.False(Directory.Exists(observedStagingDirectory));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        AssertNoTempOrStagingEntries(seriesDir);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StagingRestoreFailure_NonEmptyCreatedStagingDirectoryAndPartialFileArePreserved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, _, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        string? observedStagingDirectory = null;
        string? partialFilePath = null;
        IChapterPartMerger fakeMerger = Substitute.For<IChapterPartMerger>();
        fakeMerger
            .RestoreChapterPartsAsync(
                Arg.Any<string>(),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<List<FoundChapter>>>(call =>
            {
                string outputDirectory = call.ArgAt<string>(2);
                observedStagingDirectory = outputDirectory;
                partialFilePath = Path.Combine(outputDirectory, "partial-restore.cbz");
                // Simulate a concurrent/partial writer having populated the directory: the
                // cleanup must never recursively remove a non-empty created directory.
                File.WriteAllText(partialFilePath, "partial restored content");
                return Task.FromException<List<FoundChapter>>(
                    new InvalidOperationException("injected restore staging failure")
                );
            });
        ChapterMergeRevertService service = CreateService(db, fakeMerger);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevertMergedChapterAsync(loaded, ct)
        );
        Assert.Equal("injected restore staging failure", error.Message);
        Assert.NotNull(observedStagingDirectory);
        Assert.NotNull(partialFilePath);
        Assert.True(Directory.Exists(seriesDir));
        Assert.True(Directory.Exists(observedStagingDirectory));
        Assert.Equal("partial restored content", await File.ReadAllTextAsync(partialFilePath, ct));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
        IReadOnlyDictionary<string, long> versionsAfter =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);
        Assert.Equal(versionsBefore, versionsAfter);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergedChapterRowRenamedDuringStaging_RefusesWithZeroJournalBackupDbAndVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        const string renamedFileName = "Chapter 20-renamed.cbz";
        string renamedRelativePath = Path.Combine("Test Manga", renamedFileName);
        bool hookInvoked = false;
        using (
            ChapterMergeRevertService.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                using ApplicationDbContext concurrent = _database.CreateContext();
                Chapter row = concurrent.Chapters.Single(c => c.Id == chapter.Id);
                row.FileName = renamedFileName;
                row.RelativePath = renamedRelativePath;
                concurrent.SaveChanges();
            })
        )
        {
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
            Assert.Contains(
                "changed after the revert was staged",
                ex.Message,
                StringComparison.Ordinal
            );
            Assert.Contains($"chapter row {chapter.Id}", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(restored1));
        Assert.False(File.Exists(restored2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter fresh = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(renamedFileName, fresh.FileName);
        Assert.Equal(renamedRelativePath, fresh.RelativePath);
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergedChapterRowDeletedDuringStaging_RefusesWithZeroJournalBackupDbAndVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        IReadOnlyDictionary<string, long> versionsBefore =
            LibraryArchiveMutationGate.GetMutationVersions([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        using (
            ChapterMergeRevertService.BeginAfterStagingHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                using ApplicationDbContext concurrent = _database.CreateContext();
                concurrent.MergedChapterInfos.RemoveRange(
                    concurrent.MergedChapterInfos.Where(m => m.ChapterId == chapter.Id)
                );
                concurrent.Chapters.Remove(concurrent.Chapters.Single(c => c.Id == chapter.Id));
                concurrent.SaveChanges();
            })
        )
        {
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
            Assert.Contains(
                "removed after the revert was staged",
                ex.Message,
                StringComparison.Ordinal
            );
            Assert.Contains($"chapter row {chapter.Id}", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(restored1));
        Assert.False(File.Exists(restored2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        AssertNoTempOrStagingEntries(seriesDir);
        AssertVersionsUnchanged(versionsBefore, [_notUpscaledRoot]);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergedChapterRowRenamedAfterPublish_SaveGuardRejectsBeforeSaveAndPreservesJournalAndRestore()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        long versionBefore = MutationGateTestSupport.Version(_notUpscaledRoot);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        const string renamedFileName = "Chapter 20-renamed.cbz";
        string renamedRelativePath = Path.Combine("Test Manga", renamedFileName);
        bool hookInvoked = false;
        using (
            ChapterMergeRevertService.BeginAfterPublishHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                using ApplicationDbContext concurrent = _database.CreateContext();
                Chapter row = concurrent.Chapters.Single(c => c.Id == chapter.Id);
                row.FileName = renamedFileName;
                row.RelativePath = renamedRelativePath;
                concurrent.SaveChanges();
            })
        )
        {
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
        }

        Assert.True(hookInvoked);
        // The concurrent rename survives; the save guard rejected the revert before overwriting
        // or deleting the merged row. The pre-commit rollback is refused by the recovery guard
        // because the persisted target row no longer matches the journal, so the journal and the
        // published restored parts stay untouched for recovery rather than being silently lost.
        Assert.Single(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.True(File.Exists(restored1));
        Assert.True(File.Exists(restored2));
        AssertNoTempOrStagingArtifactsExceptJournal(seriesDir);
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement([_notUpscaledRoot]),
            MutationGateTestSupport.Version(_notUpscaledRoot)
        );
        using (
            LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch([
                _notUpscaledRoot,
            ])
        )
        {
            Assert.NotNull(batch);
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter fresh = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(renamedFileName, fresh.FileName);
        Assert.Equal(renamedRelativePath, fresh.RelativePath);
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergedChapterRowDeletedAfterPublish_SaveGuardRejectsAndLeavesJournalAndRestoreForRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMergedAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.png", Encoding.UTF8.GetBytes("page-0")),
            ("0001.png", Encoding.UTF8.GetBytes("page-1"))
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        long versionBefore = MutationGateTestSupport.Version(_notUpscaledRoot);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter loaded = await LoadChapterAsync(db, chapter.Id, ct);
        ChapterMergeRevertService service = CreateService(db);

        bool hookInvoked = false;
        using (
            ChapterMergeRevertService.BeginAfterPublishHookForTest(_ =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                using ApplicationDbContext concurrent = _database.CreateContext();
                concurrent.MergedChapterInfos.RemoveRange(
                    concurrent.MergedChapterInfos.Where(m => m.ChapterId == chapter.Id)
                );
                concurrent.Chapters.Remove(concurrent.Chapters.Single(c => c.Id == chapter.Id));
                concurrent.SaveChanges();
            })
        )
        {
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                service.RevertMergedChapterAsync(loaded, ct)
            );
        }

        Assert.True(hookInvoked);
        // The commit witness is ambiguous (the merged row vanished before the save), so the
        // journal and published restored parts must stay untouched for recovery and the merged
        // row must not be resurrected.
        Assert.Single(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.True(File.Exists(restored1));
        Assert.True(File.Exists(restored2));
        AssertNoTempOrStagingArtifactsExceptJournal(seriesDir);
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement([_notUpscaledRoot]),
            MutationGateTestSupport.Version(_notUpscaledRoot)
        );
        using (
            LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch([
                _notUpscaledRoot,
            ])
        )
        {
            Assert.NotNull(batch);
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == chapter.Id, ct));
    }

    private async Task<(Library Library, Manga Manga, Chapter Chapter)> SeedMergedAsync(
        CancellationToken ct,
        bool upscaled = false,
        bool baseInPlace = false
    )
    {
        await using ApplicationDbContext setup = await _database.CreateContextAsync(ct);
        UpscalerProfile? profile = null;
        if (upscaled)
        {
            profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
        }

        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = upscaled ? _upscaledRoot : null,
            UpscalerProfile = profile,
            UpscaleOnIngest = upscaled,
            MergeChapterParts = true,
        };
        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            Library = library,
            MergeChapterParts = true,
            ShouldUpscale = upscaled,
        };
        var merged = new Chapter
        {
            FileName = "Chapter 20.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            Manga = manga,
            IsUpscaled = upscaled,
            UpscalerProfile = profile,
        };
        setup.Libraries.Add(library);
        setup.MangaSeries.Add(manga);
        setup.Chapters.Add(merged);
        await setup.SaveChangesAsync(ct);

        string firstFileName = baseInPlace ? "Chapter 20.cbz" : "Chapter 20.1.cbz";
        string firstChapterNumber = baseInPlace ? "20" : "20.1";
        setup.MergedChapterInfos.Add(
            new MergedChapterInfo
            {
                ChapterId = merged.Id,
                MergedChapterNumber = "20",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = firstFileName,
                        ChapterNumber = firstChapterNumber,
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 20", "20"),
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                        OriginalComicInfoXml =
                            "<ComicInfo><Series>Test Manga</Series><Number>20</Number></ComicInfo>",
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                        PageNames = ["0001.png"],
                        StartPageIndex = 1,
                        EndPageIndex = 1,
                        OriginalComicInfoXml =
                            "<ComicInfo><Series>Test Manga</Series><Number>20.2</Number></ComicInfo>",
                    },
                ],
            }
        );
        await setup.SaveChangesAsync(ct);
        Directory.CreateDirectory(Path.Combine(_notUpscaledRoot, "Test Manga"));
        Directory.CreateDirectory(Path.Combine(_upscaledRoot, "Test Manga"));
        return (library, manga, merged);
    }

    private static async Task<Chapter> LoadChapterAsync(
        ApplicationDbContext db,
        int chapterId,
        CancellationToken ct
    ) =>
        await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.Id == chapterId, ct);

    private static ChapterMergeRevertService CreateService(ApplicationDbContext db)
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
        return CreateService(db, merger);
    }

    private static ChapterMergeRevertService CreateService(
        ApplicationDbContext db,
        IChapterPartMerger merger
    )
    {
        var upscalerJson = new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );
        return new ChapterMergeRevertService(
            db,
            merger,
            Substitute.For<IChapterChangedNotifier>(),
            upscalerJson,
            Substitute.For<ITaskQueue>(),
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            NullLogger<ChapterMergeRevertService>.Instance,
            TestSchedulerFactory.CreateSubstitute()
        );
    }

    private static void CreateCbz(string path, params (string Name, byte[] Payload)[] pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] payload) in pages)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(name, payload);
            stream.Write(pageBytes, 0, pageBytes.Length);
        }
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

    private static void AssertNoTempOrStagingArtifactsExceptJournal(string directory)
    {
        Assert.DoesNotContain(Directory.GetFiles(directory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || (
                Path.GetFileName(path)
                    .StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal)
                && !Path.GetFileName(path)
                    .StartsWith(TempSiblingPath.MergeJournalPrefix, StringComparison.Ordinal)
            )
        );
    }

    private static void AssertNoTempOrStagingEntries(string directory, string? allowFile = null)
    {
        foreach (string path in Directory.GetFileSystemEntries(directory))
        {
            if (
                allowFile is not null
                && string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(allowFile),
                    StringComparison.Ordinal
                )
            )
            {
                continue;
            }

            string name = Path.GetFileName(path);
            Assert.False(
                path.EndsWith(".tmp", StringComparison.Ordinal)
                    || name.StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal),
                $"Unexpected temp/staging entry '{path}' remained."
            );
        }
    }
}
