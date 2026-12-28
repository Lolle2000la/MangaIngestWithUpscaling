using System.Text;
using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins pending journal recovery for ingest merges whose consumed inputs live under an
///     additional (ingest) root: offline recovery must acquire a session covering those recorded
///     roots, delete the consumed file through the mutation guard and clear the journal, while the
///     guard still refuses protected/aliased files and malformed journals stay untouched.
/// </summary>
[Collection(JournalCacheTestCollection.Name)]
public class ChapterMergePendingRecoveryAdditionalRootsTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;
    private readonly string _ingestRoot;

    public ChapterMergePendingRecoveryAdditionalRootsTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("merge-pending-additional-roots-").FullName;
        _notUpscaledRoot = Path.Combine(_root, "not-upscaled");
        _upscaledRoot = Path.Combine(_root, "upscaled");
        _ingestRoot = Path.Combine(_root, "ingest");
        Directory.CreateDirectory(_notUpscaledRoot);
        Directory.CreateDirectory(_upscaledRoot);
        Directory.CreateDirectory(_ingestRoot);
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
    public async Task RecoverLibraryAsync_CommittedIngestMergeJournalWithAdditionalRoot_DeletesConsumedIngestFileAndClearsJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string operationId = "ingestaddroot1";
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                operationId,
                ct
            );
        }

        (string targetPath, string consumedPath, string journalPath) =
            await WriteCommittedIngestJournalAsync(
                library,
                manga,
                targetChapterId,
                operationId,
                ct
            );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.Changed);
        Assert.False(summary.NeedsAttention);
        Assert.Null(summary.ConflictReason);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(consumedPath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("merged-target", await File.ReadAllTextAsync(targetPath, ct));
        Assert.False(
            ChapterMergePendingRecovery.HasPendingJournals([_notUpscaledRoot, _upscaledRoot])
        );

        ChapterMergePendingRecoverySummary second =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );
        Assert.False(second.Changed);
        Assert.False(second.NeedsAttention);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAllLibrariesAsync_StartupRecovery_RecoversCommittedIngestMergeJournalWithAdditionalRoot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string operationId = "ingestaddroot2";
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                operationId,
                ct
            );
        }

        (string targetPath, string consumedPath, string journalPath) =
            await WriteCommittedIngestJournalAsync(
                library,
                manga,
                targetChapterId,
                operationId,
                ct
            );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverAllLibrariesAsync(db, NullLogger.Instance, ct);

        Assert.True(summary.Changed);
        Assert.False(summary.NeedsAttention);
        Assert.Null(summary.ConflictReason);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(consumedPath));
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_ConsumedFileAliasingProtectedOriginalUnderAdditionalRoot_IsPreservedAndRefused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string operationId = "ingestaddalias";
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                operationId,
                ct,
                addProtectedOriginalRow: true
            );
        }

        (string targetPath, string consumedPath, string journalPath) =
            await WriteCommittedIngestJournalAsync(
                library,
                manga,
                targetChapterId,
                operationId,
                ct
            );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.NotNull(summary.ConflictReason);
        Assert.Contains("refused", summary.ConflictReason!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "does not cover root",
            summary.ConflictReason!,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(consumedPath));
        Assert.Equal("ingest-input", await File.ReadAllTextAsync(consumedPath, ct));
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_MalformedAndInvalidAdditionalRootJournals_LeaveJournalsUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
            };
            setup.Libraries.Add(library);
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string malformedTarget = Path.Combine(seriesDir, "Chapter 1.cbz");
        string malformedJournal = ChapterMergeJournal.GetJournalPath(malformedTarget, "malformed");
        await File.WriteAllTextAsync(malformedJournal, "{ not valid json", ct);

        string invalidRootTarget = Path.Combine(seriesDir, "Chapter 2.cbz");
        string invalidRootJournal = ChapterMergeJournal.GetJournalPath(
            invalidRootTarget,
            "invalidroot"
        );
        await ChapterMergeJournal.WriteAsync(
            invalidRootJournal,
            new ChapterMergeJournalRecord
            {
                OperationId = "invalidroot",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                AdditionalRoots = ["bad\0root"],
                TargetFullPath = invalidRootTarget,
                TargetPostHash = "hash",
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.NotNull(summary.ConflictReason);
        Assert.True(File.Exists(malformedJournal));
        Assert.True(File.Exists(invalidRootJournal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_NoPendingJournals_ReturnsEmptyWithoutAcquiringHeldGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
            };
            setup.Libraries.Add(library);
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [_notUpscaledRoot, _upscaledRoot],
            ct
        );
        ChapterMergePendingRecoverySummary summary = await ChapterMergePendingRecovery
            .RecoverLibraryAsync(db, library, NullLogger.Instance, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.False(summary.Changed);
        Assert.False(summary.NeedsAttention);
        Assert.Empty(summary.Results);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_AfterCachedEmptyProbe_RawDeepExternalJournalIsDiscoveredAndRecovered()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library { Name = "Library", NotUpscaledLibraryPath = _notUpscaledRoot };
            setup.Libraries.Add(library);
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "published-target", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "rawdeepjournal");

        Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_notUpscaledRoot]));
        Assert.Empty(ChapterMergePendingRecovery.EnumerateJournalPaths([_notUpscaledRoot]));

        string rawJournal = JsonSerializer.Serialize(
            new
            {
                SchemaVersion = ChapterMergeJournal.CurrentSchemaVersion,
                OperationId = "rawdeepjournal",
                Kind = "Merge",
                LibraryId = library.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = targetHash,
                Phase = "Published",
            }
        );
        await File.WriteAllTextAsync(journalPath, rawJournal, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.Changed);
        Assert.False(summary.NeedsAttention);
        Assert.False(File.Exists(targetPath));
        Assert.False(File.Exists(journalPath));
        Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_notUpscaledRoot]));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_RecoversCommittedIngestJournalWithAdditionalRootBeforePlanning()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string operationId = "coordaddroot";
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                operationId,
                ct
            );
        }

        (string targetPath, string consumedPath, string journalPath) =
            await WriteCommittedIngestJournalAsync(
                library,
                manga,
                targetChapterId,
                operationId,
                ct
            );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(consumedPath));
        Assert.True(File.Exists(targetPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.Chapters.AnyAsync(c => c.Id == targetChapterId, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_JournalDiscoveredUnderGateWithNewAdditionalRoot_RetriesAndRecovers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secondIngestRoot = Path.Combine(_root, "ingest2");
        Directory.CreateDirectory(secondIngestRoot);
        string staleOperationId = "coordgate1";
        string newOperationId = "coordgate2";
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                newOperationId,
                ct,
                ingestRootPaths: [_ingestRoot, secondIngestRoot]
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string staleTarget = Path.Combine(seriesDir, "Chapter 19.cbz");
        string staleJournal = ChapterMergeJournal.GetJournalPath(staleTarget, staleOperationId);
        await WriteStalePublishedJournalAsync(
            staleJournal,
            staleOperationId,
            library,
            manga,
            staleTarget,
            Path.Combine("Test Manga", "Chapter 19.cbz"),
            [_ingestRoot],
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        Task coordinatorTask;
        string targetPath;
        string consumedPath;
        string journalPath;
        await using (
            LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [_notUpscaledRoot, _upscaledRoot],
                ct
            )
        )
        {
            coordinatorTask = coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                _notUpscaledRoot,
                expected: 2,
                ct
            );

            ChapterMergeJournal.Delete(staleJournal);
            (targetPath, consumedPath, journalPath) =
                await WriteCommittedIngestJournalUnderRootAsync(
                    library,
                    manga,
                    targetChapterId,
                    newOperationId,
                    secondIngestRoot,
                    ct
                );
            Assert.False(File.Exists(staleJournal));
            Assert.True(File.Exists(journalPath));
            Assert.True(File.Exists(consumedPath));
        }

        await coordinatorTask.WaitAsync(TimeSpan.FromSeconds(15), ct);

        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(consumedPath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("merged-target", await File.ReadAllTextAsync(targetPath, ct));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.Chapters.AnyAsync(c => c.Id == targetChapterId, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_UnconfiguredAdditionalRoot_IsRejectedAndVictimPreserved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string operationId = "ingestunconfigured";
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                operationId,
                ct
            );
        }

        string outsideRoot = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outsideRoot);
        string victimPath = Path.Combine(outsideRoot, "victim.cbz");
        string victimHash = await WriteTextAndHashAsync(victimPath, "victim-bytes", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, operationId);
        await WriteCommittedJournalAsync(
            journalPath,
            library,
            manga,
            targetChapterId,
            operationId,
            targetPath,
            targetHash,
            [outsideRoot],
            victimPath,
            victimHash,
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.NotNull(summary.ConflictReason);
        Assert.Contains("not strictly inside any recorded root", summary.ConflictReason!);
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(victimPath));
        Assert.Equal("victim-bytes", await File.ReadAllTextAsync(victimPath, ct));
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_VolumeRootAdditionalRoot_IsRejectedAndVictimPreserved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string operationId = "ingestvolumeroot";
        string volumeRoot = Path.GetPathRoot(_root)!;
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                operationId,
                ct,
                ingestRootPath: volumeRoot
            );
        }

        string victimPath = Path.Combine(_root, "volume-victim.cbz");
        string victimHash = await WriteTextAndHashAsync(victimPath, "volume-victim", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, operationId);
        await WriteCommittedJournalAsync(
            journalPath,
            library,
            manga,
            targetChapterId,
            operationId,
            targetPath,
            targetHash,
            [volumeRoot],
            victimPath,
            victimHash,
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.NotNull(summary.ConflictReason);
        Assert.Contains("not strictly inside any recorded root", summary.ConflictReason!);
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(victimPath));
        Assert.Equal("volume-victim", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoveryGuard_WhenHeldBatchDoesNotCoverConfiguredIngestRoot_RefusesAndPreservesFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string operationId = "heldcovers";
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                operationId,
                ct
            );
        }

        string ingestDir = Path.Combine(_ingestRoot, "Test Manga");
        Directory.CreateDirectory(ingestDir);
        string consumedPath = Path.Combine(ingestDir, "Chapter 20.1.cbz");
        await WriteTextAndHashAsync(consumedPath, "ingest-input", ct);
        string targetPath = Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 20.cbz");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library loadedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        await using LibraryMutationBatch heldBatch =
            await LibraryArchiveMutationGate.AcquireBatchAsync([_notUpscaledRoot], ct);
        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                loadedLibrary,
                heldBatch,
                NullLogger.Instance
            );
        var record = new ChapterMergeJournalRecord
        {
            OperationId = operationId,
            Kind = ChapterMergeJournalKind.Merge,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = targetChapterId,
            LibraryRoot = _notUpscaledRoot,
            UpscaledLibraryRoot = _upscaledRoot,
            AdditionalRoots = [_ingestRoot],
            TargetFullPath = targetPath,
        };

        ArchiveDecision decision = await guard.DeleteAsync(record, consumedPath, ct);

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("does not cover root", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(consumedPath));
        Assert.Equal("ingest-input", await File.ReadAllTextAsync(consumedPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_JournalReplacedWhileWaitingOnGate_RecoversNewJournalInsteadOfStaleList()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string staleOperationId = "gatefresh1";
        string newOperationId = "gatefresh2";
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                newOperationId,
                ct
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string staleTarget = Path.Combine(seriesDir, "Chapter 19.cbz");
        string staleJournal = ChapterMergeJournal.GetJournalPath(staleTarget, staleOperationId);
        await WriteStalePublishedJournalAsync(
            staleJournal,
            staleOperationId,
            library,
            manga,
            staleTarget,
            Path.Combine("Test Manga", "Chapter 19.cbz"),
            [_ingestRoot],
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Task<ChapterMergePendingRecoverySummary> recoveryTask;
        string targetPath;
        string consumedPath;
        string journalPath;
        await using (
            LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [_notUpscaledRoot, _upscaledRoot],
                ct
            )
        )
        {
            recoveryTask = ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );
            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                _notUpscaledRoot,
                expected: 2,
                ct
            );

            ChapterMergeJournal.Delete(staleJournal);
            (targetPath, consumedPath, journalPath) =
                await WriteCommittedIngestJournalUnderRootAsync(
                    library,
                    manga,
                    targetChapterId,
                    newOperationId,
                    _ingestRoot,
                    ct
                );
            Assert.False(File.Exists(staleJournal));
            Assert.True(File.Exists(journalPath));
            Assert.True(File.Exists(consumedPath));
        }

        ChapterMergePendingRecoverySummary summary = await recoveryTask.WaitAsync(
            TimeSpan.FromSeconds(15),
            ct
        );

        Assert.True(summary.Changed);
        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        ChapterMergeRecoveryResult result = Assert.Single(summary.Results);
        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, result.Outcome);
        Assert.True(result.DbCommitted);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(consumedPath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("merged-target", await File.ReadAllTextAsync(targetPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_JournalDiscoveredUnderGateWithNewAdditionalRoot_RetriesWithCombinedRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secondIngestRoot = Path.Combine(_root, "ingest2");
        Directory.CreateDirectory(secondIngestRoot);
        string staleOperationId = "gateunion1";
        string newOperationId = "gateunion2";
        Library library;
        Manga manga;
        int targetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedCommittedMergeAsync(
                setup,
                newOperationId,
                ct,
                ingestRootPaths: [_ingestRoot, secondIngestRoot]
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string staleTarget = Path.Combine(seriesDir, "Chapter 19.cbz");
        string staleJournal = ChapterMergeJournal.GetJournalPath(staleTarget, staleOperationId);
        await WriteStalePublishedJournalAsync(
            staleJournal,
            staleOperationId,
            library,
            manga,
            staleTarget,
            Path.Combine("Test Manga", "Chapter 19.cbz"),
            [_ingestRoot],
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Task<ChapterMergePendingRecoverySummary> recoveryTask;
        string targetPath;
        string consumedPath;
        string journalPath;
        await using (
            LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [_notUpscaledRoot, _upscaledRoot],
                ct
            )
        )
        {
            recoveryTask = ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );
            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                _notUpscaledRoot,
                expected: 2,
                ct
            );

            ChapterMergeJournal.Delete(staleJournal);
            (targetPath, consumedPath, journalPath) =
                await WriteCommittedIngestJournalUnderRootAsync(
                    library,
                    manga,
                    targetChapterId,
                    newOperationId,
                    secondIngestRoot,
                    ct
                );
            Assert.False(File.Exists(staleJournal));
            Assert.True(File.Exists(journalPath));
            Assert.True(File.Exists(consumedPath));
        }

        ChapterMergePendingRecoverySummary summary = await recoveryTask.WaitAsync(
            TimeSpan.FromSeconds(15),
            ct
        );

        Assert.True(summary.Changed);
        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        ChapterMergeRecoveryResult result = Assert.Single(summary.Results);
        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, result.Outcome);
        Assert.True(result.DbCommitted);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(consumedPath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("merged-target", await File.ReadAllTextAsync(targetPath, ct));
    }

    private async Task WriteStalePublishedJournalAsync(
        string journalPath,
        string operationId,
        Library library,
        Manga manga,
        string targetPath,
        string targetRelativePath,
        IReadOnlyList<string> additionalRoots,
        CancellationToken ct
    ) =>
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = operationId,
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                AdditionalRoots = additionalRoots.ToList(),
                TargetFullPath = targetPath,
                TargetRelativePath = targetRelativePath,
                TargetPreExisted = false,
                TargetPostHash = "stale-hash",
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );

    private async Task WriteCommittedJournalAsync(
        string journalPath,
        Library library,
        Manga manga,
        int targetChapterId,
        string operationId,
        string targetPath,
        string targetHash,
        IReadOnlyList<string> additionalRoots,
        string consumedPath,
        string consumedHash,
        CancellationToken ct
    )
    {
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = operationId,
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = targetChapterId,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                AdditionalRoots = additionalRoots.ToList(),
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = targetHash,
                ExpectedPageCount = 1,
                ExpectedPageNames = ["0000.png"],
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = consumedPath,
                        RelativePath = Path.GetFileName(consumedPath),
                        ContentHash = consumedHash,
                        Role = "OriginalPart",
                    },
                ],
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
    }

    private async Task<(Library Library, Manga Manga, int TargetChapterId)> SeedCommittedMergeAsync(
        ApplicationDbContext setup,
        string operationId,
        CancellationToken ct,
        bool addProtectedOriginalRow = false,
        string? ingestRootPath = null,
        IReadOnlyList<string>? ingestRootPaths = null
    )
    {
        IReadOnlyList<string> configuredIngestRoots = ingestRootPaths is { Count: > 0 }
            ? ingestRootPaths
            : [ingestRootPath ?? _ingestRoot];
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = _upscaledRoot,
            MergeChapterParts = true,
            IngestPaths = configuredIngestRoots
                .Select((path, index) => new LibraryIngestPath { Path = path, SortOrder = index })
                .ToList(),
        };
        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            Library = library,
            MergeChapterParts = true,
        };
        var target = new Chapter
        {
            FileName = "Chapter 20.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            Manga = manga,
        };
        setup.Libraries.Add(library);
        setup.MangaSeries.Add(manga);
        setup.Chapters.Add(target);
        if (addProtectedOriginalRow)
        {
            // A chapter row whose stored relative path resolves into the ingest root protects
            // that file as an original even though it lives under the journal's additional root.
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.1.cbz",
                    RelativePath = Path.Combine("..", "ingest", "Test Manga", "Chapter 20.1.cbz"),
                    Manga = manga,
                }
            );
        }

        await setup.SaveChangesAsync(ct);
        setup.MergedChapterInfos.Add(
            new MergedChapterInfo
            {
                ChapterId = target.Id,
                MergedChapterNumber = "20",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        OperationId = operationId,
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                ],
            }
        );
        await setup.SaveChangesAsync(ct);
        return (library, manga, target.Id);
    }

    private Task<(
        string TargetPath,
        string ConsumedPath,
        string JournalPath
    )> WriteCommittedIngestJournalAsync(
        Library library,
        Manga manga,
        int targetChapterId,
        string operationId,
        CancellationToken ct
    ) =>
        WriteCommittedIngestJournalUnderRootAsync(
            library,
            manga,
            targetChapterId,
            operationId,
            _ingestRoot,
            ct
        );

    private async Task<(
        string TargetPath,
        string ConsumedPath,
        string JournalPath
    )> WriteCommittedIngestJournalUnderRootAsync(
        Library library,
        Manga manga,
        int targetChapterId,
        string operationId,
        string additionalIngestRoot,
        CancellationToken ct
    )
    {
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string ingestSeriesDir = Path.Combine(additionalIngestRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(ingestSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string consumedPath = Path.Combine(ingestSeriesDir, "Chapter 20.1.cbz");
        string consumedHash = await WriteTextAndHashAsync(consumedPath, "ingest-input", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, operationId);
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = operationId,
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = targetChapterId,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                AdditionalRoots = [additionalIngestRoot],
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = targetHash,
                ExpectedPageCount = 1,
                ExpectedPageNames = ["0000.png"],
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = consumedPath,
                        RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                        ContentHash = consumedHash,
                        Role = "OriginalPart",
                    },
                ],
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
        return (targetPath, consumedPath, journalPath);
    }

    private async Task<string> WriteTextAndHashAsync(
        string path,
        string content,
        CancellationToken ct
    )
    {
        await File.WriteAllTextAsync(path, content, ct);
        return ContentHash.ComputeSha256Hex(Encoding.UTF8.GetBytes(content));
    }

    private static ChapterMergeCoordinator CreateCoordinator(ApplicationDbContext db)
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
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            NullLogger<ChapterMergeCoordinator>.Instance,
            TestSchedulerFactory.CreateSubstitute(),
            postCommitRecoveryService: null
        );
    }
}
