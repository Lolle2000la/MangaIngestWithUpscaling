using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

[RegisterScoped]
public partial class LibraryIntegrityChecker(
    ApplicationDbContext dbContext,
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    IMetadataHandlingService metadataHandling,
    IChapterInIngestRecognitionService chapterRecognitionService,
    IChapterProcessingService chapterProcessingService,
    ITaskQueue taskQueue,
    ICbzConverter cbzConverter,
    ILogger<LibraryIntegrityChecker> logger,
    IOptions<IntegrityCheckerConfig> configOptions,
    ISplitProcessingCoordinator splitProcessingCoordinator,
    ISplitProcessingStateManager stateManager,
    IStringLocalizer<LibraryIntegrityChecker> localizer,
    UnifiedTaskScheduler taskScheduler,
    IChapterMergePostCommitRecoveryService? postCommitRecoveryService = null,
    LibraryArchiveInspector? archiveInspector = null,
    IChapterUpscaleSyncService? upscaleSyncService = null,
    IChapterUpscaleMetadataService? upscaleMetadataService = null,
    IDeletionMarkerQuery? deletionMarkers = null,
    IChapterPageIndexingService? pageIndexingService = null
) : ILibraryIntegrityChecker
{
    // Bound concurrency to avoid overloading disk/CPU and to keep services thread-safe
    private readonly int _maxDegreeOfParallelism = Math.Clamp(
        configOptions?.Value?.MaxParallelism ?? Environment.ProcessorCount,
        2,
        64
    );

    private readonly int _progressReportInterval = Math.Clamp(
        configOptions?.Value?.MaxParallelism ?? Environment.ProcessorCount,
        10,
        64
    );

    private readonly bool _fixImageExtensions = configOptions?.Value?.FixImageExtensions ?? false;

    /// <summary>
    /// Single-open archive reader for the healthy integrity paths. Injected by tests that count
    /// archive opens; production uses the default instance.
    /// </summary>
    private readonly LibraryArchiveInspector _archiveInspector = archiveInspector
        ?? new LibraryArchiveInspector();

    private readonly IDeletionMarkerQuery? _deletionMarkers = deletionMarkers;

    private readonly IntegrityCounters _counters = new();
    private readonly LibraryIntegrityTestSeams _testSeams = new();
    private readonly object _mutationEpochCoordinatorSync = new();
    private LibraryMutationEpochCoordinator? _mutationEpochCoordinator;

    /// <summary>Number of usable mutation commit epochs created for this checker instance.</summary>
    internal int MutationEpochCreateCount => _counters.ReadEpochCreate();

    /// <summary>
    /// Number of fresh original archive index loads performed for mutation epochs. In scenarios
    /// that reuse one mutation batch this is the exact epoch-load count (one per batch). It does
    /// not include cached-index republication reloads after a batch commits: those are separate
    /// and stay bounded rather than per chapter.
    /// </summary>
    internal long MutationEpochOriginalIndexLoadCount => _counters.ReadEpochIndexLoad();

    /// <summary>Number of fresh all-root filename map builds performed inside mutation epochs.</summary>
    internal long MutationEpochFilenameMapBuildCount => _counters.ReadEpochFilenameMapBuild();

    /// <summary>Number of library-wide candidate-ownership title snapshots built by this checker.</summary>
    internal long CandidateOwnershipLibrarySnapshotBuildCount =>
        _counters.ReadOwnershipSnapshotBuild();

    /// <summary>Number of row candidates evaluated by moved-original conflict detection.</summary>
    internal long MovedOriginalConflictRowEvaluationCount =>
        _counters.ReadMovedOriginalConflictRowEvaluations();

    /// <summary>
    /// Number of full library chapter-snapshot loads performed for orphan scans: the initial
    /// snapshot load plus any fail-closed full reload after the snapshot was marked dirty.
    /// </summary>
    internal long OrphanSnapshotFullReloadCount => _counters.ReadOrphanSnapshotFullReload();

    /// <summary>
    /// Number of chapter rows read into an orphan scan snapshot, across the initial load, any
    /// full reloads and targeted delta refreshes.
    /// </summary>
    internal long OrphanSnapshotRowsLoadedCount => _counters.ReadOrphanSnapshotRowsLoaded();

    /// <summary>
    /// Number of targeted chapter-key refresh queries applied to an orphan scan snapshot
    /// (fresh lookups by id, relative path or manga/file-name key plus fresh slow-path checks).
    /// </summary>
    internal long OrphanSnapshotTargetedRefreshCount =>
        _counters.ReadOrphanSnapshotTargetedRefresh();

    /// <summary>Number of recursive filename-map builds for <paramref name="root" />.</summary>
    internal int GetFilenameMapBuildCount(string root) => _counters.GetFilenameMapBuildCount(root);

    /// <summary>Per-root recursive filename-map build counts for this checker instance.</summary>
    internal IReadOnlyDictionary<string, int> FilenameMapBuildCountsByRoot =>
        _counters.ReadFilenameMapBuildCounts();

    /// <summary>
    /// Typed test-only hooks for deterministic missing-commit concurrency/fault injection. Null in
    /// production; no production path depends on a test hook being installed.
    /// </summary>
    internal LibraryIntegrityCheckerTestHooks? TestHooks
    {
        get => _testSeams.Hooks;
        set => _testSeams.Hooks = value;
    }

    /// <inheritdoc/>
    public async Task<bool> CheckIntegrity(CancellationToken? cancellationToken = null)
    {
        return await CheckIntegrity(new Progress<IntegrityProgress>(_ => { }), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> CheckIntegrity(
        IProgress<IntegrityProgress> progress,
        CancellationToken? cancellationToken = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;

        // Load libraries just for progress grouping; chapter processing will be parallelized per-library
        var libraries = await dbContext
            .Libraries.AsNoTracking()
            .Include(l => l.UpscalerProfile)
            .Include(l => l.MangaSeries)
                .ThenInclude(m => m.Chapters)
                    .ThenInclude(c => c.UpscalerProfile)
            .Include(l => l.MangaSeries)
                .ThenInclude(m => m.OtherTitles)
            .ToListAsync(ct);

        int totalChapters = libraries.SelectMany(l => l.MangaSeries).Sum(m => m.Chapters.Count);
        int current = 0;
        progress.Report(
            new IntegrityProgress(totalChapters, current, "all", "Starting integrity check")
        );
        // Track any change flag across libraries in a thread-safe way
        int anyChange = 0;

        foreach (Library library in libraries)
        {
            progress.Report(
                new IntegrityProgress(totalChapters, current, "library", $"Checking {library.Name}")
            );

            bool libraryChanged = await CheckIntegrity(
                library,
                new Progress<IntegrityProgress>(p =>
                {
                    int currentAfter = current;
                    if (p.Scope == "chapter")
                    {
                        // Atomically increment the shared chapter counter; cap separately for reporting
                        currentAfter = Interlocked.Increment(ref current);
                    }

                    int cappedCurrent = currentAfter > totalChapters ? totalChapters : currentAfter;
                    progress.Report(
                        new IntegrityProgress(
                            totalChapters,
                            cappedCurrent,
                            p.Scope,
                            p.StatusMessage
                        )
                    );
                }),
                ct
            );

            if (libraryChanged)
            {
                Interlocked.Exchange(ref anyChange, 1);
            }

            progress.Report(
                new IntegrityProgress(
                    totalChapters,
                    current,
                    "library",
                    $"Completed {library.Name}"
                )
            );
        }

        progress.Report(new IntegrityProgress(totalChapters, totalChapters, "all", "Completed"));
        return anyChange == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> CheckIntegrity(
        Library library,
        CancellationToken? cancellationToken = null
    )
    {
        return await CheckIntegrity(
            library,
            new Progress<IntegrityProgress>(_ => { }),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<bool> CheckIntegrity(
        Library library,
        IProgress<IntegrityProgress> progress,
        CancellationToken? cancellationToken = null
    )
    {
        return await CheckIntegrity(
            library,
            progress,
            checkpoint: null,
            onCheckpoint: null,
            cancellationToken
        );
    }

    private const int CheckpointChapterInterval = 25;

    /// <inheritdoc />
    public async Task<bool> CheckIntegrity(
        Library library,
        IProgress<IntegrityProgress> progress,
        IntegrityCheckCheckpoint? checkpoint,
        Func<IntegrityCheckCheckpoint, CancellationToken, Task<bool>>? onCheckpoint,
        CancellationToken? cancellationToken = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        await using var scanCache = new LibraryScanCache(_counters);
        SurfacePreservedSafetyArtifactsInLibraryRoots(
            library,
            "library scan",
            ct,
            scanCache,
            deferLegacyPartialWarnings: true
        );
        ArchiveDecision? rootDecision = await GetLibraryRootScanDecisionAsync(library, ct);
        if (rootDecision is { } rootFailure)
        {
            if (rootFailure.Action == ArchiveMutationDecision.Unavailable)
            {
                logger.LogWarning(
                    "Skipping integrity check of library {LibraryName} because a configured library root is unavailable (missing or inaccessible): {Reason}. Preserving all files and rows.",
                    library.Name,
                    rootFailure.Reason
                );
            }
            else
            {
                logger.LogError(
                    "Refusing to check integrity of library {LibraryName} because its configured roots were refused: {Reason}",
                    library.Name,
                    rootFailure.Reason
                );
            }

            EmitPreservedLegacyPartialWarnings(library, scanCache);
            return false;
        }

        (bool mergeRecoveryChanged, bool mergeRecoveryNeedsAttention) =
            await RecoverPendingMergeJournalsForLibraryAsync(
                library,
                "library scan",
                ct,
                scanCache
            );
        if (mergeRecoveryNeedsAttention)
        {
            // Pending journal recovery needs attention: fail closed before any legacy cleanup,
            // chapter repair, missing-row commit or orphan adoption can mutate this scope.
            EmitPreservedLegacyPartialWarnings(library, scanCache);
            return mergeRecoveryChanged;
        }

        bool legacyPartialsChanged = await CleanupBrokenLegacyPartialsAsync(library, scanCache, ct);
        int anyChange = mergeRecoveryChanged || legacyPartialsChanged ? 1 : 0;
        int? initialLastCompletedChapterId = checkpoint?.LastCompletedChapterId;
        bool chaptersPhaseAlreadyCompleted = checkpoint?.ChaptersPhaseCompleted ?? false;
        int totalChaptersInLibrary;

        if (chaptersPhaseAlreadyCompleted)
        {
            totalChaptersInLibrary = await dbContext
                .Chapters.Where(c => c.Manga!.Library!.Id == library.Id)
                .CountAsync(ct);
            logger.LogInformation(
                "Resuming integrity check of library {LibraryName} at orphan scan (chapter phase already completed).",
                library.Name
            );
            progress.Report(
                new IntegrityProgress(
                    totalChaptersInLibrary,
                    totalChaptersInLibrary,
                    "library",
                    $"Checking orphans in {library.Name}"
                )
            );
        }
        else
        {
            // Parallelize per-chapter within the library using fresh DbContexts per task.
            // Deterministic ascending ID ordering lets the contiguous low-water mark advance safely
            // even though workers complete out of order.
            List<int> allChapterIds = await dbContext
                .Chapters.AsNoTracking()
                .Where(c => c.Manga!.Library!.Id == library.Id)
                .OrderBy(c => c.Id)
                .Select(c => c.Id)
                .ToListAsync(ct);
            totalChaptersInLibrary = allChapterIds.Count;

            List<int> chapterIds;
            int skippedCount;
            if (initialLastCompletedChapterId is int resumeAfterId)
            {
                chapterIds = allChapterIds.Where(id => id > resumeAfterId).ToList();
                skippedCount = totalChaptersInLibrary - chapterIds.Count;
                logger.LogInformation(
                    "Resuming integrity check of library {LibraryName} after chapter {LastCompletedChapterId} ({Skipped}/{Total} already completed, {Remaining} remaining).",
                    library.Name,
                    resumeAfterId,
                    skippedCount,
                    totalChaptersInLibrary,
                    chapterIds.Count
                );
            }
            else
            {
                chapterIds = allChapterIds;
                skippedCount = 0;
            }

            int currentInLibrary = skippedCount;
            progress.Report(
                new IntegrityProgress(
                    totalChaptersInLibrary,
                    currentInLibrary,
                    "library",
                    $"Checking {library.Name}"
                )
            );

            // Preload immutable chapter-graph snapshots in bounded id batches so the parallel
            // workers never issue one tracked chapter load each. Each worker still creates a fresh
            // context for its writes and required queries and validates the live row against its
            // snapshot before writing; no tracked context is shared between workers.
            Dictionary<int, Chapter> chapterSnapshots = await LoadChapterSnapshotsByIdsAsync(
                chapterIds,
                ct
            );

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = _maxDegreeOfParallelism,
                CancellationToken = ct,
            };

            var busyChapterIds = new ConcurrentBag<int>();
            var checkpointTracker = new ContiguousChapterCheckpointTracker(
                chapterIds,
                initialLastCompletedChapterId
            );
            int completedSinceLastCheckpoint = 0;
            int? lastPersistedChapterId = initialLastCompletedChapterId;
            bool lastPersistedChaptersPhaseCompleted = false;
            bool chaptersPhaseCompleted = false;
            using var checkpointSaveLock = new SemaphoreSlim(1, 1);

            async Task PersistCheckpointAsync(
                bool phaseCompleted,
                CancellationToken persistCt,
                bool resetIntervalCounter = false
            )
            {
                if (onCheckpoint is null)
                {
                    return;
                }

                await checkpointSaveLock.WaitAsync(persistCt);
                try
                {
                    if (resetIntervalCounter)
                    {
                        if (
                            Volatile.Read(ref completedSinceLastCheckpoint)
                            < CheckpointChapterInterval
                        )
                        {
                            return;
                        }

                        Interlocked.Exchange(ref completedSinceLastCheckpoint, 0);
                    }

                    // Re-read the live contiguous low-water mark inside the lock so concurrent
                    // callers can never persist a stale or regressed chapter ID.
                    int? currentLowWaterMark = checkpointTracker.LowWaterMarkChapterId;
                    bool chapterIdAdvanced =
                        currentLowWaterMark.HasValue
                        && (
                            !lastPersistedChapterId.HasValue
                            || currentLowWaterMark.Value > lastPersistedChapterId.Value
                        );
                    bool phaseTransitioned = phaseCompleted && !lastPersistedChaptersPhaseCompleted;

                    if (!chapterIdAdvanced && !phaseTransitioned)
                    {
                        return;
                    }

                    int? nextChapterId = chapterIdAdvanced
                        ? currentLowWaterMark
                        : lastPersistedChapterId;
                    bool nextPhaseCompleted = phaseCompleted || lastPersistedChaptersPhaseCompleted;
                    var nextCheckpoint = new IntegrityCheckCheckpoint(
                        nextChapterId,
                        nextPhaseCompleted
                    );

                    // Advance the in-memory persisted watermark only after durable confirmation so
                    // transient write failures are retried on the next interval or exit flush.
                    if (await onCheckpoint(nextCheckpoint, persistCt))
                    {
                        lastPersistedChapterId = nextChapterId;
                        lastPersistedChaptersPhaseCompleted = nextPhaseCompleted;
                    }
                }
                finally
                {
                    checkpointSaveLock.Release();
                }
            }

            try
            {
                await Parallel.ForEachAsync(chapterIds, parallelOptions, async (chapterId, token) =>
                {
                    (bool changed, bool wasBusy) = await ProcessChapterWithLeasingAsync(
                        chapterId,
                        chapterSnapshots,
                        scanCache,
                        busyChapterIds,
                        token
                    );
                    if (changed)
                    {
                        Interlocked.Exchange(ref anyChange, 1);
                    }

                    if (!wasBusy)
                    {
                        checkpointTracker.MarkCompleted(chapterId);
                    }

                    int curr = Interlocked.Increment(ref currentInLibrary);
                    // Report progress every few chapters, and always at the last chapter
                    if (curr % _progressReportInterval == 0 || curr == totalChaptersInLibrary)
                    {
                        progress.Report(
                            new IntegrityProgress(
                                totalChaptersInLibrary,
                                curr,
                                "chapter",
                                $"Checked chapter {chapterId} in {library.Name}"
                            )
                        );
                    }

                    if (
                        !wasBusy
                        && onCheckpoint is not null
                        && Interlocked.Increment(ref completedSinceLastCheckpoint)
                            >= CheckpointChapterInterval
                    )
                    {
                        await PersistCheckpointAsync(
                            phaseCompleted: false,
                            token,
                            resetIntervalCounter: true
                        );
                    }
                });

                if (
                    !busyChapterIds.IsEmpty
                    && await RetryBusyChaptersWithLeasingAsync(
                        busyChapterIds,
                        chapterSnapshots,
                        scanCache,
                        $"library '{library.Name}'",
                        ct,
                        onChapterCompleted: id => checkpointTracker.MarkCompleted(id)
                    )
                )
                {
                    Interlocked.Exchange(ref anyChange, 1);
                }

                // Missing-chapter removal intents remain in memory in scanCache; if interrupted
                // before this commit finishes, any flagged missing chapter is safely deferred to
                // the next full integrity check.
                if (await CommitPendingMissingChaptersAsync(library, scanCache, ct))
                {
                    Interlocked.Exchange(ref anyChange, 1);
                }

                // Only mark the chapter phase complete when every remaining chapter finished;
                // permanently busy chapters must not be skipped on a resumed run.
                chaptersPhaseCompleted = checkpointTracker.IsComplete;
            }
            finally
            {
                // Flush progress on normal chapter-phase exit, cancellation, or error using
                // CancellationToken.None so shutdown/Ctrl+C still persists the low-water mark.
                await PersistCheckpointAsync(chaptersPhaseCompleted, CancellationToken.None);
            }
        }

        // Check for orphaned files after processing existing chapters
        bool orphanedFilesFound = await CheckForOrphanedFiles(
            library,
            progress,
            totalChaptersInLibrary,
            ct,
            scanCache: scanCache
        );
        if (orphanedFilesFound)
        {
            Interlocked.Exchange(ref anyChange, 1);
        }

        progress.Report(
            new IntegrityProgress(
                totalChaptersInLibrary,
                totalChaptersInLibrary,
                "library",
                $"Completed {library.Name}"
            )
        );
        return anyChange == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> CheckIntegrity(Manga manga, CancellationToken? cancellationToken = null)
    {
        return await CheckIntegrity(
            manga,
            new Progress<IntegrityProgress>(_ => { }),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<bool> CheckIntegrity(
        Manga manga,
        IProgress<IntegrityProgress> progress,
        CancellationToken? cancellationToken = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        await using var scanCache = new LibraryScanCache(_counters);
        Library? library = manga.Library;
        if (library is null)
        {
            library = await dbContext
                .Libraries.AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == manga.LibraryId, ct);
            library ??= await dbContext
                .Libraries.AsNoTracking()
                .FirstOrDefaultAsync(l => l.MangaSeries.Any(m => m.Id == manga.Id), ct);
        }

        if (library is not null)
        {
            SurfacePreservedSafetyArtifactsInLibraryRoots(
                library,
                $"manga scan of '{manga.PrimaryTitle}'",
                ct,
                scanCache
            );
        }

        ArchiveDecision? rootDecision = library is null
            ? null
            : await GetLibraryRootScanDecisionAsync(library, ct);
        if (rootDecision is { } rootFailure && library is not null)
        {
            if (rootFailure.Action == ArchiveMutationDecision.Unavailable)
            {
                logger.LogWarning(
                    "Skipping integrity check of manga {SeriesTitle} in library {LibraryName} because a configured library root is unavailable (missing or inaccessible): {Reason}. Preserving all files and rows.",
                    manga.PrimaryTitle,
                    library.Name,
                    rootFailure.Reason
                );
            }
            else
            {
                logger.LogError(
                    "Refusing to check integrity of manga {SeriesTitle} in library {LibraryName} because its configured roots were refused: {Reason}",
                    manga.PrimaryTitle,
                    library.Name,
                    rootFailure.Reason
                );
            }

            return false;
        }

        bool mergeRecoveryChanged = false;
        bool mergeRecoveryNeedsAttention = false;
        if (library is not null)
        {
            (mergeRecoveryChanged, mergeRecoveryNeedsAttention) =
                await RecoverPendingMergeJournalsForLibraryAsync(
                    library,
                    $"manga scan of '{manga.PrimaryTitle}'",
                    ct,
                    scanCache
                );
        }

        if (mergeRecoveryNeedsAttention)
        {
            // Fail closed before chapter checks, missing-row commits or orphan adoption can mutate
            // anything in this manga's scope.
            return mergeRecoveryChanged;
        }

        int totalChapters = await dbContext
            .Chapters.Where(c => c.MangaId == manga.Id)
            .CountAsync(ct);
        int current = 0;
        progress.Report(
            new IntegrityProgress(totalChapters, current, "manga", $"Checking {manga.PrimaryTitle}")
        );

        List<int> chapterIds = await dbContext
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == manga.Id)
            .Select(c => c.Id)
            .ToListAsync(ct);
        // Preload immutable chapter-graph snapshots in bounded id batches so the parallel
        // workers never issue one tracked chapter load each. Each worker still creates a fresh
        // context for its writes and required queries and validates the live row against its
        // snapshot before writing; no tracked context is shared between workers.
        Dictionary<int, Chapter> chapterSnapshots = await LoadChapterSnapshotsByIdsAsync(
            chapterIds,
            ct
        );
        int anyChange = mergeRecoveryChanged ? 1 : 0;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _maxDegreeOfParallelism,
            CancellationToken = ct,
        };

        var busyChapterIds = new ConcurrentBag<int>();
        await Parallel.ForEachAsync(chapterIds, parallelOptions, async (chapterId, token) =>
        {
            (bool changed, _) = await ProcessChapterWithLeasingAsync(
                chapterId,
                chapterSnapshots,
                scanCache,
                busyChapterIds,
                token
            );
            if (changed)
            {
                Interlocked.Exchange(ref anyChange, 1);
            }

            int curr = Interlocked.Increment(ref current);
            progress.Report(
                new IntegrityProgress(
                    totalChapters,
                    curr,
                    "chapter",
                    $"Checked chapter {chapterId} in {manga.PrimaryTitle}"
                )
            );
        });

        if (
            !busyChapterIds.IsEmpty
            && await RetryBusyChaptersWithLeasingAsync(
                busyChapterIds,
                chapterSnapshots,
                scanCache,
                $"manga '{manga.PrimaryTitle}'",
                ct
            )
        )
        {
            Interlocked.Exchange(ref anyChange, 1);
        }

        if (library != null)
        {
            if (await CommitPendingMissingChaptersAsync(library, scanCache, ct))
            {
                Interlocked.Exchange(ref anyChange, 1);
            }

            bool orphanChanged = await CheckForOrphanedFiles(
                library,
                progress,
                totalChapters,
                ct,
                targetManga: manga,
                scanCache: scanCache
            );
            if (orphanChanged)
            {
                Interlocked.Exchange(ref anyChange, 1);
            }
        }

        progress.Report(
            new IntegrityProgress(
                totalChapters,
                totalChapters,
                "manga",
                $"Completed {manga.PrimaryTitle}"
            )
        );
        return anyChange == 1;
    }

    private const int MaxDynamicLeaseRetryAttempts = 3;

    private async Task<(bool Changed, bool WasBusy)> ProcessChapterWithLeasingAsync(
        int chapterId,
        IReadOnlyDictionary<int, Chapter> chapterSnapshots,
        LibraryScanCache scanCache,
        ConcurrentBag<int> busyChapterIds,
        CancellationToken ct
    )
    {
        TaskExecutionScope? execContext = TaskExecutionContext.Current;
        if (execContext is not null)
        {
            using IDisposable? lease = await execContext.TryAcquireDynamicLeaseAsync(
                [TaskLockRequest.Chapter(chapterId, TaskLockMode.Exclusive)],
                ct
            );
            if (lease is null)
            {
                busyChapterIds.Add(chapterId);
                return (false, true);
            }

            chapterSnapshots.TryGetValue(chapterId, out Chapter? leasedSnapshot);
            bool leasedChanged = await ProcessChapterByIdAsync(leasedSnapshot, ct, scanCache);
            return (leasedChanged, false);
        }

        chapterSnapshots.TryGetValue(chapterId, out Chapter? chapterSnapshot);
        bool changed = await ProcessChapterByIdAsync(chapterSnapshot, ct, scanCache);
        return (changed, false);
    }

    private async Task<bool> RetryBusyChaptersWithLeasingAsync(
        ConcurrentBag<int> busyChapterIds,
        IReadOnlyDictionary<int, Chapter> chapterSnapshots,
        LibraryScanCache scanCache,
        string scopeDescription,
        CancellationToken ct,
        Action<int>? onChapterCompleted = null
    )
    {
        bool anyChange = false;
        List<int> remaining = busyChapterIds.Distinct().ToList();
        for (
            int attempt = 1;
            attempt <= MaxDynamicLeaseRetryAttempts && remaining.Count > 0;
            attempt++
        )
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
            var nextBusy = new ConcurrentBag<int>();
            foreach (int chapterId in remaining)
            {
                (bool changed, bool wasBusy) = await ProcessChapterWithLeasingAsync(
                    chapterId,
                    chapterSnapshots,
                    scanCache,
                    nextBusy,
                    ct
                );
                if (changed)
                {
                    anyChange = true;
                }

                if (!wasBusy)
                {
                    onChapterCompleted?.Invoke(chapterId);
                }
            }

            remaining = nextBusy.Distinct().ToList();
        }

        foreach (int chapterId in remaining)
        {
            logger.LogWarning(
                "Skipping chapter {ChapterId} in {ScopeDescription} because it remained busy after {MaxAttempts} dynamic lease retry attempts.",
                chapterId,
                scopeDescription,
                MaxDynamicLeaseRetryAttempts
            );
        }

        return anyChange;
    }

    /// <inheritdoc/>
    public async Task<bool> CheckIntegrity(
        Chapter chapter,
        CancellationToken? cancellationToken = null
    )
    {
        try
        {
            CancellationToken ct = cancellationToken ?? CancellationToken.None;
            await using var scanCache = new LibraryScanCache(_counters);
            Library? library = await ResolveChapterLibraryAsync(chapter, ct);
            if (library is not null)
            {
                SurfacePreservedSafetyArtifactsInLibraryRoots(
                    library,
                    $"chapter scan of '{chapter.FileName}'",
                    ct,
                    scanCache
                );
            }

            ArchiveDecision? rootDecision = await GetLibraryRootScanDecisionAsync(library, ct);
            if (rootDecision is { } rootFailure)
            {
                if (rootFailure.Action == ArchiveMutationDecision.Unavailable)
                {
                    logger.LogWarning(
                        "Refusing to check integrity of chapter {chapterFileName} ({chapterId}) of {seriesTitle} because the library root is unavailable (the not-upscaled library root is missing or inaccessible or could not be inspected): {Reason}. Preserving the chapter and its files; treating the chapter as needing attention.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle,
                        rootFailure.Reason
                    );
                }
                else
                {
                    logger.LogError(
                        "Refusing to check integrity of chapter {chapterFileName} ({chapterId}) of {seriesTitle} because its library's configured roots were refused: {Reason}. Preserving the chapter and its files.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle,
                        rootFailure.Reason
                    );
                }

                return true; // Root refusal/unavailability needs attention and must not mutate anything
            }

            bool mergeRecoveryChanged = false;
            bool mergeRecoveryNeedsAttention = false;
            if (library is not null)
            {
                (mergeRecoveryChanged, mergeRecoveryNeedsAttention) =
                    await RecoverPendingMergeJournalsForChapterAsync(
                        chapter,
                        library,
                        $"chapter scan of '{chapter.FileName}'",
                        cancellationToken ?? CancellationToken.None,
                        scanCache
                    );
            }

            if (mergeRecoveryNeedsAttention)
            {
                // Fail closed before original/upscaled repair, missing-row commits or orphan
                // reconciliation can mutate this chapter's scope.
                return mergeRecoveryChanged;
            }

            var chapterInspections = new ChapterArchiveInspectionSlot();
            var origIntegrity = await CheckOriginalIntegrity(
                chapter,
                cancellationToken,
                scanCache,
                chapterInspections
            );
            bool missingCommitChanged = false;
            if (library is not null)
            {
                missingCommitChanged = await CommitPendingMissingChaptersAsync(
                    library,
                    scanCache,
                    cancellationToken ?? CancellationToken.None
                );
            }

            var upscaledIntegrity = IntegrityCheckResult.Ok;
            if (
                origIntegrity != IntegrityCheckResult.Missing
                && origIntegrity != IntegrityCheckResult.Invalid
                && origIntegrity != IntegrityCheckResult.MaybeInProgress
            )
                upscaledIntegrity = await CheckUpscaledIntegrity(
                    chapter,
                    cancellationToken,
                    scanCache,
                    chapterInspections.Original
                );

            bool chapterChanged =
                origIntegrity != IntegrityCheckResult.Ok
                || upscaledIntegrity != IntegrityCheckResult.Ok
                || missingCommitChanged;
            if (chapterChanged)
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) of {seriesTitle} has integrity issues. Original: {origIntegrity}, Upscaled: {upscaledIntegrity}. Check the other log messages for more information on the cause of this.\n\nNote that this doesn't have to be a problem as many problems can and probably were corrected.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle,
                    origIntegrity,
                    upscaledIntegrity
                );
            }

            bool orphanChanged = await ReconcileOrphansForChapterMangaAsync(
                chapter,
                scanCache,
                cancellationToken ?? CancellationToken.None
            );
            return chapterChanged || orphanChanged || mergeRecoveryChanged;
        }
        catch (OperationCanceledException)
            when (cancellationToken is { IsCancellationRequested: true })
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An error occurred while checking integrity of chapter {chapterFileName} ({chapterId}) of {seriesTitle}.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            return true; // An error indicates a problem that needs attention
        }
    }

    /// <summary>
    /// Resolves the owning library for a chapter, loading it through the context when the
    /// navigation properties are not populated. Returns null when no library can be resolved.
    /// </summary>
    private async Task<Library?> ResolveChapterLibraryAsync(
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        Library? library = chapter.Manga?.Library;
        if (library != null)
        {
            return library;
        }

        int mangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
        if (mangaId != 0)
        {
            Manga? manga = await dbContext
                .MangaSeries.AsNoTracking()
                .Include(m => m.Library)
                .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
            if (manga?.Library != null)
            {
                return manga.Library;
            }
        }

        int libraryId = chapter.Manga is { LibraryId: > 0 } mangaNavigation
            ? mangaNavigation.LibraryId
            : 0;

        if (libraryId > 0)
        {
            return await dbContext
                .Libraries.AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == libraryId, cancellationToken);
        }

        return null;
    }

    private async Task<(
        bool Changed,
        bool NeedsAttention
    )> RecoverPendingMergeJournalsForLibraryAsync(
        Library library,
        string scanScope,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        try
        {
            if (
                scanCache is not null
                && !scanCache.HasJournalFilesUnderAnyRoot(
                    ChapterMergeLibraryMutation.Roots(library)
                )
            )
            {
                return (false, false);
            }

            ChapterMergePendingRecoverySummary summary =
                await ChapterMergePendingRecovery.RecoverLibraryAsync(
                    dbContext,
                    library,
                    logger,
                    cancellationToken,
                    postCommitRecoveryService is null ? null : postCommitRecoveryService.HandleAsync
                );
            if (summary.Changed)
            {
                logger.LogInformation(
                    "Recovered pending merge/revert journals in library {LibraryName} before {ScanScope}.",
                    library.Name,
                    scanScope
                );
            }

            if (summary.NeedsAttention)
            {
                logger.LogWarning(
                    "Pending merge/revert journal recovery in library {LibraryName} before {ScanScope} needs attention: {Reason}. The journals were left untouched.",
                    library.Name,
                    scanScope,
                    summary.ConflictReason ?? "unresolved journal conflict"
                );
            }

            return (summary.Changed, summary.NeedsAttention);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Pending merge/revert journal recovery in library {LibraryName} before {ScanScope} failed; the scan continues without touching the journals.",
                library.Name,
                scanScope
            );
            return (false, true);
        }
    }

    /// <summary>
    ///     Fast no-journal path for a single-chapter scan: only the chapter's own series directory
    ///     (and a library root for root-level chapters) is inspected shallowly. When no journal is
    ///     present no recursive walk of the library root happens; when one is present the normal
    ///     library-scoped recovery runs under the library mutation gate.
    /// </summary>
    private async Task<(
        bool Changed,
        bool NeedsAttention
    )> RecoverPendingMergeJournalsForChapterAsync(
        Chapter chapter,
        Library library,
        string scanScope,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        var candidateDirectories = new List<(string Root, string Directory)>();
        var seenCandidates = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (string? root in ChapterMergeLibraryMutation.Roots(library))
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (seenCandidates.Add(root))
            {
                candidateDirectories.Add((root, root));
            }

            if (!string.IsNullOrWhiteSpace(chapter.RelativePath))
            {
                string? directory = Path.GetDirectoryName(Path.Combine(root, chapter.RelativePath));
                if (!string.IsNullOrWhiteSpace(directory) && seenCandidates.Add(directory))
                {
                    candidateDirectories.Add((root, directory));
                }
            }
        }

        bool anyJournal = candidateDirectories.Any(candidate =>
            ChapterMergeJournal
                .EnumerateJournalFilesInDirectory(candidate.Directory, candidate.Root)
                .Count > 0
        );
        if (!anyJournal)
        {
            return (false, false);
        }

        return await RecoverPendingMergeJournalsForLibraryAsync(
            library,
            scanScope,
            cancellationToken,
            scanCache
        );
    }

    /// <summary>
    /// Surfaces durable <c>.miwu-staged-*</c>, <c>.miwu-backup-*</c> and <c>.miwu-delete-*</c>
    /// safety artifacts plus legacy <c>.part-&lt;32hex&gt;.&lt;ext&gt;</c> upscale staging files
    /// preserved in the configured library roots. Surfacing itself is read-only: nothing is
    /// created, written, moved, adopted or deleted. Roots that are missing, offline or unreadable
    /// are skipped with a debug log so the scan does not fail or mutate anything. When the caller is
    /// the top-level library integrity check, legacy partial candidates are collected in
    /// <paramref name="scanCache" /> instead of being warned here so a guarded cleanup pass can
    /// decide whether to delete a broken chapter staging file with a usable canonical sibling or
    /// emit exactly one preserved warning for it; other scan entry points keep immediate warnings.
    /// </summary>
    private void SurfacePreservedSafetyArtifactsInLibraryRoots(
        Library? library,
        string scanScope,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null,
        bool deferLegacyPartialWarnings = false
    )
    {
        if (library is null)
        {
            return;
        }

        if (scanCache is not null)
        {
            scanCache.TryRunSafetyArtifactSurfaceOnce(library, seen =>
                SurfacePreservedSafetyArtifactsInLibraryRootsCore(
                    library,
                    scanScope,
                    seen,
                    cancellationToken,
                    deferLegacyPartialWarnings ? scanCache : null
                )
            );
            return;
        }

        SurfacePreservedSafetyArtifactsInLibraryRootsCore(
            library,
            scanScope,
            new HashSet<string>(StringComparer.Ordinal),
            cancellationToken,
            deferredLegacyPartialCache: null
        );
    }

    /// <summary>
    /// Read-only root walk used by <see cref="SurfacePreservedSafetyArtifactsInLibraryRoots" />.
    /// When <paramref name="deferredLegacyPartialCache" /> is non-null, legacy partial staging files
    /// are recorded there for the guarded cleanup pass instead of being warned immediately.
    /// </summary>
    private void SurfacePreservedSafetyArtifactsInLibraryRootsCore(
        Library library,
        string scanScope,
        HashSet<string> seen,
        CancellationToken cancellationToken,
        LibraryScanCache? deferredLegacyPartialCache
    )
    {
        SurfacePreservedSafetyArtifactsInRoot(
            library,
            library.NotUpscaledLibraryPath,
            "not-upscaled",
            scanScope,
            seen,
            cancellationToken,
            deferredLegacyPartialCache
        );
        SurfacePreservedSafetyArtifactsInRoot(
            library,
            library.UpscaledLibraryPath,
            "upscaled",
            scanScope,
            seen,
            cancellationToken,
            deferredLegacyPartialCache
        );
    }

    private void SurfacePreservedSafetyArtifactsInRoot(
        Library library,
        string? root,
        string rootKind,
        string scanScope,
        HashSet<string> seen,
        CancellationToken cancellationToken,
        LibraryScanCache? deferredLegacyPartialCache
    )
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        try
        {
            if (!Directory.Exists(root))
            {
                logger.LogDebug(
                    "Skipping preserved safety artifact inspection in the {RootKind} library root '{Root}' during {ScanScope} because the directory is missing or inaccessible.",
                    rootKind,
                    root,
                    scanScope
                );
                return;
            }

            // One tree pass filters both .miwu-* safety artifacts and legacy .part-<32hex>.<ext>
            // upscale staging names instead of walking the full tree once per wildcard pattern.
            foreach (
                string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            )
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                string name = Path.GetFileName(file);
                if (TempSiblingPath.IsUpscaleRunArtifactName(name))
                {
                    // Run-owned transient staging output / private source snapshot of an active (or
                    // interrupted) upscale. Upscaling no longer holds the library gate during
                    // inference, so a scan can observe these legitimately; they are not preserved
                    // recovery artifacts and must not be surfaced as warnings. Crash-left artifacts
                    // are intentionally left untouched (not reclaimed and not surfaced): there is
                    // no safe active-run coordination yet, so removing them could delete bytes an
                    // in-flight run still owns.
                    continue;
                }

                bool isSafetyArtifact = name.StartsWith(
                    TempSiblingPath.SafetyTempPrefix,
                    StringComparison.Ordinal
                );
                bool isLegacyPartial = TempSiblingPath.IsLegacyPartialName(name);
                if (!isSafetyArtifact && !isLegacyPartial)
                {
                    continue;
                }

                if (!seen.Add(file))
                {
                    continue;
                }

                string artifactKind;
                if (TempSiblingPath.IsStagedSafetyName(name))
                {
                    artifactKind = "staged publish archive";
                }
                else if (TempSiblingPath.IsBackupSafetyName(name))
                {
                    artifactKind = "backup archive";
                }
                else if (TempSiblingPath.IsSafetyQuarantineName(name))
                {
                    artifactKind = "quarantined duplicate/recovery file";
                }
                else if (TempSiblingPath.IsMergeJournalName(name))
                {
                    artifactKind = "merge/revert recovery journal";
                }
                else if (TempSiblingPath.IsQuarantineSafetyName(name))
                {
                    artifactKind = "quarantined duplicate/recovery file";
                }
                else if (TempSiblingPath.IsRootAliasProbeName(name))
                {
                    // Root alias probe markers hold no recovery bytes and are reclaimed by the
                    // mutation-time stale probe sweep; never warn or mutate them during a scan.
                    continue;
                }
                else if (isLegacyPartial)
                {
                    if (deferredLegacyPartialCache is not null)
                    {
                        deferredLegacyPartialCache.AddDeferredLegacyPartialCandidate(
                            library,
                            new LibraryScanCache.DeferredLegacyPartialCandidate(
                                file,
                                root,
                                rootKind,
                                scanScope
                            )
                        );
                        continue;
                    }

                    artifactKind = "legacy partial upscale staging file";
                }
                else
                {
                    artifactKind = "unrecognized safety artifact";
                }

                logger.LogWarning(
                    "Preserved {ArtifactKind} '{ArtifactPath}' was found in the {RootKind} library root during {ScanScope}; it is a preserved recovery/staging artifact requiring attention and was left untouched.",
                    artifactKind,
                    file,
                    rootKind,
                    scanScope
                );
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not inspect the {RootKind} library root '{Root}' for preserved safety artifacts during {ScanScope}.",
                rootKind,
                root,
                scanScope
            );
        }
    }

    /// <summary>
    /// Non-mutating scan-entry guard over the central root alias policy. Returns null when the scan
    /// may proceed: either the library has no configured upscaled root (originals are still checked
    /// normally) or the policy allows the operation. Returns the refusal/unavailability decision
    /// when the configured roots are equal, symlink-aliased, bind-mounted or otherwise unverifiable
    /// (<see cref="ArchiveMutationDecision.Refuse" />) or when a configured root is missing or
    /// unreadable (<see cref="ArchiveMutationDecision.Unavailable" />). Scans never write a probe
    /// marker.
    /// </summary>
    private async Task<ArchiveDecision?> GetLibraryRootScanDecisionAsync(
        Library? library,
        CancellationToken cancellationToken
    )
    {
        if (library is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            // Legacy original-only libraries keep working, but a missing/inaccessible
            // not-upscaled root must still be reported as unavailable rather than as "missing"
            // originals that would remove rows.
            string? notRoot = library.NotUpscaledLibraryPath;
            if (string.IsNullOrWhiteSpace(notRoot))
            {
                return new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    "the not-upscaled library root is not configured"
                );
            }

            if (!Directory.Exists(notRoot))
            {
                return new ArchiveDecision(
                    ArchiveMutationDecision.Unavailable,
                    $"the not-upscaled library root '{notRoot}' is missing or inaccessible"
                );
            }

            try
            {
                using IEnumerator<string> enumerator = Directory
                    .EnumerateFileSystemEntries(notRoot)
                    .GetEnumerator();
                _ = enumerator.MoveNext();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ArchiveDecision(
                    ArchiveMutationDecision.Unavailable,
                    $"the not-upscaled library root '{notRoot}' is missing or inaccessible ({ex.GetType().Name}: {ex.Message})"
                );
            }

            return null;
        }

        ArchiveDecision decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        return decision.Action == ArchiveMutationDecision.Proceed ? null : decision;
    }

    /// <summary>
    /// Mutation-entry guard over the central root alias policy: an actual file mutation requires
    /// <see cref="ArchiveMutationDecision.Proceed" /> (never a probe-less scan decision), except
    /// that a library with no configured upscaled root keeps the legacy original-only behavior.
    /// Any other decision leaves every file and row untouched.
    /// </summary>
    internal async Task<bool> EnsureRootAllowsMutationAsync(
        Library? library,
        string operation,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    )
    {
        if (library is null)
        {
            logger.LogWarning(
                "Refusing {Operation}: the owning library is unavailable. Preserving all files and rows.",
                operation
            );
            return false;
        }

        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            // Compatible with libraries that only configure the not-upscaled root: original
            // maintenance remains allowed, but the original root must still be freshly available
            // and readable before any destructive operation.
            if (TryValidateNotUpscaledRootAvailableFresh(library, out string? rootFailure))
            {
                return true;
            }

            logger.LogWarning(
                "Refusing {Operation} for library {LibraryName}: {Reason}. Preserving all files and rows.",
                operation,
                library.Name,
                rootFailure
            );
            return false;
        }

        ArchiveDecision decision = scanCache is null
            ? await ArchiveFileSafety.EvaluateLibraryRootAliasesForMutationAsync(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
                logger,
                cancellationToken
            )
            : await scanCache.GetOrEvaluateRootMutationDecisionAsync(
                library,
                logger,
                cancellationToken
            );
        if (decision.Action == ArchiveMutationDecision.Proceed)
        {
            return true;
        }

        logger.LogWarning(
            "Refusing {Operation} for library {LibraryName}: {Reason}. Preserving all files and rows.",
            operation,
            library.Name,
            decision.Reason
        );
        return false;
    }

    /// <summary>
    /// Fresh, non-cached availability/readability check for the original library root. Used for
    /// original-only libraries where no upscaled root policy alias evaluation applies.
    /// </summary>
    private static bool TryValidateNotUpscaledRootAvailableFresh(
        Library library,
        out string? failureReason
    )
    {
        failureReason = null;
        string? notRoot = library.NotUpscaledLibraryPath;
        if (string.IsNullOrWhiteSpace(notRoot))
        {
            failureReason = "the not-upscaled library root is not configured";
            return false;
        }

        if (!Directory.Exists(notRoot))
        {
            failureReason = $"the not-upscaled library root '{notRoot}' is missing or inaccessible";
            return false;
        }

        try
        {
            using IEnumerator<string> enumerator = Directory
                .EnumerateFileSystemEntries(notRoot)
                .GetEnumerator();
            _ = enumerator.MoveNext();
        }
        catch (Exception ex)
        {
            failureReason =
                $"the not-upscaled library root '{notRoot}' is missing or inaccessible ({ex.GetType().Name}: {ex.Message})";
            return false;
        }

        return true;
    }

    private const int MaxOriginalIndexRefreshAttempts = 4;

    private static void MarkSafetyArtifactsDirty(Library? library, LibraryScanCache? scanCache) =>
        scanCache?.MarkSafetyArtifactsDirty(library);

    private static bool IsSameOrAliasPathPrecomputed(
        string? candidatePath,
        bool candidateNormalized,
        string normalizedCandidate,
        bool candidateResolved,
        string resolvedCandidate,
        string? otherPath
    )
    {
        if (string.IsNullOrEmpty(candidatePath) || string.IsNullOrEmpty(otherPath))
        {
            return false;
        }

        try
        {
            return ArchiveFileSafety.ClassifyPathIdentityWithPrecomputedCandidate(
                    candidatePath,
                    candidateNormalized,
                    normalizedCandidate,
                    candidateResolved,
                    resolvedCandidate,
                    otherPath
                ) != PathIdentity.Different;
        }
        catch
        {
            // Unverifiable paths are treated as a possible alias so a deletion is never authorized.
            return true;
        }
    }

    /// <summary>
    /// True only when an index returned by <see cref="GetOriginalArchiveIndexAsync" /> can be
    /// trusted: a stale index (invalidated after the library changed, or returned after bounded
    /// reload attempts under continuous invalidation) or an incomplete index (load failure) must
    /// never prove ownership. Guard-style consumers get this check from
    /// <see cref="OriginalArchiveIndex.Evaluate" />; any consumer that reads
    /// <see cref="OriginalArchiveIndex.Entries" /> directly must gate on this helper first.
    /// </summary>
    internal static bool IsUsableOriginalIndex(OriginalArchiveIndex index) =>
        index.IsComplete && !index.IsStale;

    private static string DescribeUnusableOriginalIndex(OriginalArchiveIndex index) =>
        index.IsStale
            ? "the original archive index is stale because the library changed after it was loaded"
            : $"the original archive index is incomplete ({index.FailureReason ?? "unknown load failure"})";

    private bool EvaluateOriginalGuard(
        OriginalArchiveIndex index,
        string? candidatePath,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        string operation
    ) =>
        EvaluateOriginalGuard(
            index,
            candidatePath,
            ownerChapterId,
            operationTargetsOwnOriginal,
            operation,
            out _
        );

    private bool EvaluateOriginalGuard(
        OriginalArchiveIndex index,
        string? candidatePath,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        string operation,
        out string? refusalReason
    )
    {
        refusalReason = null;
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            refusalReason = "the candidate archive path is empty or unavailable";
            logger.LogWarning(
                "Preserving archive during {Operation}: the candidate archive path is empty or unavailable.",
                operation
            );
            return false;
        }

        ArchiveDecision decision = index.Evaluate(
            candidatePath,
            ownerChapterId,
            operationTargetsOwnOriginal,
            logger
        );
        if (decision.Action == ArchiveMutationDecision.Proceed)
        {
            return true;
        }

        refusalReason = decision.Reason;
        logger.LogWarning(
            "Preserving archive '{CandidatePath}' during {Operation}: {Reason}",
            candidatePath,
            operation,
            decision.Reason
        );
        return false;
    }

    /// <summary>
    /// Candidate original guard for a path that is either one of the owner chapter's own indexed
    /// original entries (proven same as that entry and distinct from every other chapter) or a new
    /// orphan candidate proven distinct from every recorded original entry. Anything else — an
    /// alias of another chapter's original, a possible alias or unverifiable identity — refuses.
    /// </summary>
    private bool EvaluateOwnOriginalCandidateGuard(
        OriginalArchiveIndex index,
        string? candidatePath,
        int ownerChapterId,
        string operation,
        out string? refusalReason
    )
    {
        refusalReason = null;
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            refusalReason = "the candidate original path is empty or unavailable";
            logger.LogWarning(
                "Preserving archive during {Operation}: the candidate original path is empty or unavailable.",
                operation
            );
            return false;
        }

        ArchiveDecision decision = ArchiveFileSafety.EvaluateDuplicateDeletePath(
            index,
            candidatePath,
            ownerChapterId,
            ArchiveMutationProtectionMode.OwnOriginalOrDistinct,
            logger
        );
        if (decision.Action == ArchiveMutationDecision.Proceed)
        {
            return true;
        }

        refusalReason = decision.Reason;
        logger.LogWarning(
            "Preserving archive '{CandidatePath}' during {Operation}: {Reason}.",
            candidatePath,
            operation,
            decision.Reason
        );
        return false;
    }

    private static string? FindFirstMovedOriginalConflict(
        LibraryScanCache.LibraryMutationCommitEpoch epoch,
        OriginalArchiveIndex index,
        int ownerChapterId,
        params (string? CandidatePath, bool TargetsOwnOriginal)[] candidates
    )
    {
        foreach ((string? candidatePath, bool targetsOwnOriginal) in candidates)
        {
            string? conflict = epoch.FindMovedOriginalConflict(
                candidatePath,
                index,
                ownerChapterId,
                targetsOwnOriginal
            );
            if (conflict is not null)
            {
                return conflict;
            }
        }

        return null;
    }

    private static string? ResolveDuplicateDeleteLibraryRoot(
        Library library,
        string sourcePath,
        string preservedTargetPath
    )
    {
        string?[] roots = [library.UpscaledLibraryPath, library.NotUpscaledLibraryPath];
        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (
                ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(sourcePath, root)
                && ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(preservedTargetPath, root)
            )
            {
                return root;
            }
        }

        return null;
    }

    /// <summary>
    /// Outcome of a guarded quarantine-then-delete operation: <see cref="Deleted" /> is true only
    /// when the source was removed after the shared quarantine protocol verified the preserved
    /// target, <see cref="Verified" /> records the target's last verification state, and
    /// <see cref="Reason" /> carries the refusal/verification/restore reason otherwise.
    /// </summary>
    internal sealed record GuardedArchiveDeleteOutcome(bool Deleted, bool Verified, string? Reason);

    /// <summary>
    /// Shared guarded skeleton for quarantine-then-delete operations (byte-identical duplicate
    /// deletion and semantic superseded-upscaled deletion). Enforces the uniform safety ordering:
    /// root mutation policy, mutation epoch, activated batch context, protected-original guards
    /// before and under the alias-aware chapter write gate and mutation permit, moved-original
    /// conflict, configured-root containment/context validation (batch coverage, current complete
    /// versioned snapshot and both-ways path containment) before and under the gate, then delegates
    /// the filesystem protocol to <paramref name="executeAsync" />. The mutation version is marked
    /// only through the <c>markMutationStarting</c> callback before the source move (never on a
    /// pre-move refusal or verification failure). On success the delete deltas and empty-directory
    /// cleanup are applied; on failure a missing source path or durable quarantine artifact poisons
    /// the epoch and invalidates the shared original index, otherwise only filename maps/cache are
    /// invalidated. Cancellation performs the same dirty/poison/invalidation handling and rethrows.
    /// </summary>
    private async Task<GuardedArchiveDeleteOutcome> TryDeleteQuarantinedArchiveGuardedAsync(
        string sourcePath,
        string preservedTargetPath,
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int ownerChapterId,
        bool sourceTargetsOwnOriginal,
        bool preservedTargetTargetsOwnOriginal,
        string? sourceGuardRefusalPrefix,
        string? preservedTargetGuardRefusalPrefix,
        string operation,
        QuarantineDeleteContextPolicy contextPolicy,
        Func<Library, string, string, (string? Root, string? RefusalReason)> resolveRoot,
        Func<
            OriginalArchiveIndex,
            string,
            Action,
            CancellationToken,
            Task<QuarantineDeleteCoreResult>
        > executeAsync,
        CancellationToken cancellationToken
    )
    {
        if (!await EnsureRootAllowsMutationAsync(library, operation, scanCache, cancellationToken))
        {
            scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
            return new GuardedArchiveDeleteOutcome(
                false,
                false,
                $"the library root mutation policy refused {operation}"
            );
        }

        (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
        if (epochIndex is null || epoch is null)
        {
            string reason =
                "a fresh complete original archive index under the library mutation gate is unavailable";
            logger.LogWarning(
                "Refusing {Operation} of '{SourcePath}': {Reason}. Preserving both archives.",
                operation,
                sourcePath,
                reason
            );
            scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
            return new GuardedArchiveDeleteOutcome(false, false, reason);
        }

        ActivateMutationBatchContext(epoch);
        try
        {
            try
            {
                bool EvaluateBoth(OriginalArchiveIndex currentIndex, out string? refusalReason)
                {
                    refusalReason = null;
                    bool sourceOk;
                    string? sourceRefusal = null;
                    if (sourceTargetsOwnOriginal)
                    {
                        sourceOk = EvaluateOwnOriginalCandidateGuard(
                            currentIndex,
                            sourcePath,
                            ownerChapterId,
                            operation,
                            out sourceRefusal
                        );
                    }
                    else
                    {
                        sourceOk = EvaluateOriginalGuard(
                            currentIndex,
                            sourcePath,
                            ownerChapterId,
                            operationTargetsOwnOriginal: false,
                            operation,
                            out sourceRefusal
                        );
                    }

                    if (!sourceOk)
                    {
                        string reason = sourceRefusal
                            ?? "the protected original archive guard refused the source";
                        refusalReason = sourceGuardRefusalPrefix is null
                            ? reason
                            : $"{sourceGuardRefusalPrefix}{reason}";
                        return false;
                    }

                    bool targetOk = EvaluateOriginalGuard(
                        currentIndex,
                        preservedTargetPath,
                        ownerChapterId,
                        preservedTargetTargetsOwnOriginal,
                        operation,
                        out string? targetRefusal
                    );
                    if (!targetOk)
                    {
                        refusalReason = preservedTargetGuardRefusalPrefix is null
                            ? targetRefusal
                            : $"{preservedTargetGuardRefusalPrefix}{targetRefusal}";
                        return false;
                    }

                    return true;
                }

                if (!EvaluateBoth(epochIndex, out string? preGateGuardRefusal))
                {
                    scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                    return new GuardedArchiveDeleteOutcome(false, false, preGateGuardRefusal);
                }

                (string? resolvedRoot, string? rootRefusal) = resolveRoot(
                    library,
                    sourcePath,
                    preservedTargetPath
                );
                if (resolvedRoot is null)
                {
                    string reason = rootRefusal
                        ?? $"no configured library root strictly contains both '{sourcePath}' and '{preservedTargetPath}' in their normalized lexical and symlink-resolved physical paths";
                    logger.LogWarning(
                        "Refusing {Operation} of '{SourcePath}': {Reason}. Preserving both archives.",
                        operation,
                        sourcePath,
                        reason
                    );
                    scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                    return new GuardedArchiveDeleteOutcome(false, false, reason);
                }

                if (
                    !ArchiveFileSafety.ValidateQuarantineDeleteContext(
                        sourcePath,
                        preservedTargetPath,
                        resolvedRoot,
                        epoch.Batch,
                        epochIndex,
                        out string? preGateContextFailure,
                        policy: contextPolicy
                    )
                )
                {
                    logger.LogWarning(
                        "Refusing {Operation} of '{SourcePath}': {Reason}. Preserving both archives.",
                        operation,
                        sourcePath,
                        preGateContextFailure
                    );
                    scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                    return new GuardedArchiveDeleteOutcome(false, false, preGateContextFailure);
                }

                // Path gate + permit are acquired after the epoch's library gate.
                using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                    [sourcePath, preservedTargetPath],
                    cancellationToken
                );
                using IDisposable permit = ArchiveMutationPermit.CreateScope([
                    sourcePath,
                    preservedTargetPath,
                ]);

                OriginalArchiveIndex? currentIndex = epoch.CurrentIndex;
                if (currentIndex is null)
                {
                    string reason =
                        "a fresh complete original archive index is unavailable under the chapter write gate";
                    logger.LogWarning(
                        "Refusing {Operation} of '{SourcePath}': {Reason}. Preserving both archives.",
                        operation,
                        sourcePath,
                        reason
                    );
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                    scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                    return new GuardedArchiveDeleteOutcome(false, false, reason);
                }

                if (!EvaluateBoth(currentIndex, out string? gateGuardRefusal))
                {
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                    scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                    return new GuardedArchiveDeleteOutcome(false, false, gateGuardRefusal);
                }

                if (
                    !ArchiveFileSafety.ValidateQuarantineDeleteContext(
                        sourcePath,
                        preservedTargetPath,
                        resolvedRoot,
                        epoch.Batch,
                        currentIndex,
                        out string? gateContextFailure,
                        policy: contextPolicy
                    )
                )
                {
                    logger.LogWarning(
                        "Refusing {Operation} of '{SourcePath}': {Reason}. Preserving both archives.",
                        operation,
                        sourcePath,
                        gateContextFailure
                    );
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                    scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                    return new GuardedArchiveDeleteOutcome(false, false, gateContextFailure);
                }

                string? movedConflict = FindFirstMovedOriginalConflict(
                    epoch,
                    currentIndex,
                    ownerChapterId,
                    (sourcePath, sourceTargetsOwnOriginal),
                    (preservedTargetPath, preservedTargetTargetsOwnOriginal)
                );
                if (movedConflict is not null)
                {
                    logger.LogWarning(
                        "Preserving archive during {Operation}: {Reason}.",
                        operation,
                        movedConflict
                    );
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                    scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                    return new GuardedArchiveDeleteOutcome(false, false, movedConflict);
                }

                Action markMutationStarting = () => epoch.Batch.MarkMutationStarting();
                QuarantineDeleteCoreResult coreResult = await executeAsync(
                    currentIndex,
                    resolvedRoot,
                    markMutationStarting,
                    cancellationToken
                );

                MarkSafetyArtifactsDirty(library, scanCache);
                if (coreResult.Deleted)
                {
                    scanCache?.ApplySuccessfulFileDelete(sourcePath);
                    epoch.ApplyFileDelete(sourcePath);
                    if (
                        sourceTargetsOwnOriginal
                        && !epoch.TryRemoveChapterPathIfIndexed(ownerChapterId, sourcePath)
                    )
                    {
                        epoch.Poison();
                    }

                    InvalidateSharedOriginalIndex(library, scanCache);
                    CleanupEmptyDirectoriesAfterGuardedMutation(
                        library,
                        sourcePath,
                        libraryRoot: null
                    );
                    return new GuardedArchiveDeleteOutcome(true, coreResult.Verified, null);
                }

                if (
                    !File.Exists(sourcePath)
                    || !string.IsNullOrEmpty(coreResult.RemainingQuarantinePath)
                )
                {
                    // The delete failed but the source is absent or a durable quarantine copy
                    // remains: the epoch state is ambiguous, so poison and refresh the index.
                    logger.LogWarning(
                        "Poisoning library mutation epoch for library {LibraryName} after {Operation} of '{SourcePath}': the source is absent or a durable quarantine artifact remains ({QuarantinePath}).",
                        library.Name,
                        operation,
                        sourcePath,
                        coreResult.RemainingQuarantinePath ?? "(none)"
                    );
                    _testSeams.InvokeAfterGuardedArchiveDeleteEpochPoisoned(sourcePath);
                    epoch.Poison();
                    InvalidateSharedOriginalIndex(library, scanCache);
                }
                else
                {
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                }

                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                return new GuardedArchiveDeleteOutcome(
                    false,
                    coreResult.Verified,
                    coreResult.FailureReason
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                MarkSafetyArtifactsDirty(library, scanCache);
                if (
                    !File.Exists(sourcePath)
                    || HasDurableQuarantineArtifactInSourceDirectory(sourcePath)
                )
                {
                    _testSeams.InvokeAfterGuardedArchiveDeleteEpochPoisoned(sourcePath);
                    epoch.Poison();
                    InvalidateSharedOriginalIndex(library, scanCache);
                }
                else
                {
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                }

                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                throw;
            }
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }
    }

    /// <summary>
    /// True when a durable <c>.miwu-delete-*</c> quarantine sibling remains beside
    /// <paramref name="sourcePath" /> after an exception path (where the core cannot return its
    /// <see cref="QuarantineDeleteCoreResult.RemainingQuarantinePath" />). Fails closed when the
    /// directory cannot be inspected.
    /// </summary>
    private static bool HasDurableQuarantineArtifactInSourceDirectory(string sourcePath)
    {
        try
        {
            string? directory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                return false;
            }

            foreach (string entry in Directory.EnumerateFiles(directory))
            {
                if (TempSiblingPath.IsSafetyQuarantineName(Path.GetFileName(entry)))
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Guarded duplicate deletion under the alias-aware chapter write gate: the root mutation
    /// policy, protected-original guards, root containment/context validation and shared guarded
    /// skeleton enforce the same ordering as every guarded archive delete, then the byte-identical
    /// duplicate protocol runs without overwriting the preserved target. The batch mutation version
    /// is marked immediately before the source-to-quarantine move.
    /// </summary>
    internal async Task<GuardedArchiveDeleteOutcome> TryDeleteDuplicateFileGuardedWithOutcomeAsync(
        string sourcePath,
        string preservedTargetPath,
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int ownerChapterId,
        bool sourceTargetsOwnOriginal,
        bool preservedTargetTargetsOwnOriginal,
        string operation,
        CancellationToken cancellationToken
    )
    {
        return await TryDeleteQuarantinedArchiveGuardedAsync(
            sourcePath,
            preservedTargetPath,
            context,
            library,
            scanCache,
            ownerChapterId,
            sourceTargetsOwnOriginal,
            preservedTargetTargetsOwnOriginal,
            sourceGuardRefusalPrefix: null,
            preservedTargetGuardRefusalPrefix: null,
            operation,
            contextPolicy: QuarantineDeleteContextPolicy.Duplicate,
            resolveRoot: (lib, source, target) =>
            {
                string? root = ResolveDuplicateDeleteLibraryRoot(lib, source, target);
                return root is null
                    ? (
                        null,
                        "no configured library root strictly contains both the duplicate source and preserved target in their normalized lexical and symlink-resolved physical paths"
                    )
                    : (root, null);
            },
            executeAsync: (currentIndex, resolvedRoot, markMutationStarting, ct) =>
                ArchiveFileSafety.TryDeleteQuarantinedSourceCoreAsync(
                    sourcePath,
                    preservedTargetPath,
                    logger,
                    (candidate, _) =>
                        Task.FromResult(
                            (
                                ArchiveFileSafety.FilesAreByteIdentical(
                                    candidate,
                                    preservedTargetPath
                                ),
                                (string?)null
                            )
                        ),
                    File.Move,
                    File.Delete,
                    File.Exists,
                    ArchiveFileSafety.QuarantineDeleteProtocolPolicy.Duplicate,
                    ct,
                    beforeFirstWrite: markMutationStarting
                ),
            cancellationToken
        );
    }

    /// <summary>
    /// Boolean form of <see cref="TryDeleteDuplicateFileGuardedWithOutcomeAsync" /> for production
    /// callers that only need to know whether the source was deleted.
    /// </summary>
    private async Task<bool> TryDeleteDuplicateFileGuardedAsync(
        string sourcePath,
        string preservedTargetPath,
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int ownerChapterId,
        bool sourceTargetsOwnOriginal,
        bool preservedTargetTargetsOwnOriginal,
        string operation,
        CancellationToken cancellationToken
    ) =>
        (
            await TryDeleteDuplicateFileGuardedWithOutcomeAsync(
                sourcePath,
                preservedTargetPath,
                context,
                library,
                scanCache,
                ownerChapterId,
                sourceTargetsOwnOriginal,
                preservedTargetTargetsOwnOriginal,
                operation,
                cancellationToken
            )
        ).Deleted;

    /// <summary>
    /// Guarded deletion of a superseded upscaled orphan source whose preserved canonical target
    /// differs byte-wise. Runs through the shared guarded skeleton (root mutation policy, mutation
    /// epoch, protected-original guards before and under the alias-aware write gate, mutation
    /// permit, moved-original conflict, both-ways upscaled-root containment/context validation) and
    /// requires the preserved target to pass strict adoptable-target verification (metadata,
    /// marker, page stems, and structural/CRC32 validation of every supported image page within the
    /// shared size bounds; non-image entries skipped and no full image decode performed) both
    /// before the source is quarantined and again after the move. The held batch is marked as mutated
    /// immediately before the source-to-quarantine move (after all pre-move refusals and
    /// pre-verification), so the shared quarantine protocol publishes the mutation version whenever
    /// any filesystem write begins, including post-move verification failure, cancellation or a
    /// quarantine/restore failure. Restore is non-overwriting: if a restore fails leaving a durable
    /// <c>.miwu-delete-*.tmp</c> quarantine copy or the source absent, the epoch is poisoned and the
    /// shared original index invalidated. The preserved target is never mutated.
    /// </summary>
    private async Task<GuardedArchiveDeleteOutcome> TryDeleteSupersededUpscaledSourceGuardedAsync(
        string sourcePath,
        string preservedTargetPath,
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        Chapter chapter,
        Manga manga,
        IReadOnlyCollection<string> ownedSeriesTitles,
        string originalArchivePath,
        string operation,
        CancellationToken cancellationToken
    )
    {
        return await TryDeleteQuarantinedArchiveGuardedAsync(
            sourcePath,
            preservedTargetPath,
            context,
            library,
            scanCache,
            chapter.Id,
            sourceTargetsOwnOriginal: false,
            preservedTargetTargetsOwnOriginal: false,
            sourceGuardRefusalPrefix: "the protected original archive guard refused the superseded source: ",
            preservedTargetGuardRefusalPrefix: "the protected original archive guard refused the preserved target: ",
            operation,
            contextPolicy: QuarantineDeleteContextPolicy.SupersededUpscaledSource,
            resolveRoot: (lib, source, target) =>
            {
                string? upscaledRoot = lib.UpscaledLibraryPath;
                if (
                    string.IsNullOrWhiteSpace(upscaledRoot)
                    || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(source, upscaledRoot)
                    || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(target, upscaledRoot)
                )
                {
                    return (
                        null,
                        $"the superseded source '{source}' and preserved target '{target}' must both lie strictly under the configured upscaled library root '{upscaledRoot}' in their normalized lexical and symlink-resolved physical paths"
                    );
                }

                return (upscaledRoot, null);
            },
            executeAsync: (currentIndex, resolvedRoot, markMutationStarting, ct) =>
            {
                OriginalArchiveIndex indexForVerification = currentIndex;
                Task<(bool Verified, string? Reason)> VerifyTargetAsync(
                    CancellationToken verificationCancellationToken
                ) =>
                    UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                        new GenericFileSystem(),
                        metadataHandling,
                        logger,
                        chapter,
                        sourcePath,
                        preservedTargetPath,
                        manga.PrimaryTitle,
                        ownedSeriesTitles,
                        verificationCancellationToken,
                        protectedOriginals: indexForVerification,
                        originalArchivePathOverride: originalArchivePath,
                        suppressFailureWarning: true
                    );

                return ArchiveFileSafety.TryDeleteQuarantinedSourceCoreAsync(
                    sourcePath,
                    preservedTargetPath,
                    logger,
                    (_, verificationCancellationToken) =>
                        VerifyTargetAsync(verificationCancellationToken),
                    File.Move,
                    File.Delete,
                    File.Exists,
                    ArchiveFileSafety.QuarantineDeleteProtocolPolicy.SupersededUpscaledSource,
                    ct,
                    beforeFirstWrite: markMutationStarting,
                    afterSourceMoved: () =>
                        _testSeams.InvokeAfterSupersededUpscaledSourceMoved(
                            sourcePath,
                            preservedTargetPath
                        )
                );
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Guarded same-root archive move through the explicit archive write gate and mutation permit.
    /// The root mutation policy and both paths are validated against the protected original index
    /// before creating any target directory and again under the exclusive gate; containment,
    /// directory-entry identity and non-overwriting source/target state are checked before the
    /// verified move.
    /// </summary>
    private async Task<bool> TryMoveArchiveSameRootAsync(
        string sourcePath,
        string targetPath,
        string libraryRoot,
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int ownerChapterId,
        bool sourceTargetsOwnOriginal,
        bool targetTargetsOwnOriginal,
        bool sourceUsesOwnOrDistinctCandidateGuard,
        string operation,
        CancellationToken cancellationToken
    )
    {
        if (!await EnsureRootAllowsMutationAsync(library, operation, scanCache, cancellationToken))
        {
            return false;
        }

        (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
        if (epochIndex is null || epoch is null)
        {
            logger.LogWarning(
                "Refusing to move archive '{SourcePath}' to '{TargetPath}' during {Operation}: a fresh complete original archive index under the library mutation gate is unavailable.",
                sourcePath,
                targetPath,
                operation
            );
            scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
            return false;
        }

        ActivateMutationBatchContext(epoch);
        try
        {
            ArchiveMutationProtectionMode sourceMode =
                sourceUsesOwnOrDistinctCandidateGuard
                    ? ArchiveMutationProtectionMode.OwnOriginalOrDistinct
                : sourceTargetsOwnOriginal ? ArchiveMutationProtectionMode.OwnOriginal
                : ArchiveMutationProtectionMode.Distinct;
            ArchiveMutationProtectionMode targetMode = targetTargetsOwnOriginal
                ? ArchiveMutationProtectionMode.OwnOriginal
                : ArchiveMutationProtectionMode.Distinct;

            bool sourcePreOk = sourceUsesOwnOrDistinctCandidateGuard
                ? EvaluateOwnOriginalCandidateGuard(
                    epochIndex,
                    sourcePath,
                    ownerChapterId,
                    operation,
                    out _
                )
                : EvaluateOriginalGuard(
                    epochIndex,
                    sourcePath,
                    ownerChapterId,
                    sourceTargetsOwnOriginal,
                    operation
                );
            if (!sourcePreOk)
            {
                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
                epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                return false;
            }

            bool targetPreOk = EvaluateOriginalGuard(
                epochIndex,
                targetPath,
                ownerChapterId,
                targetTargetsOwnOriginal,
                operation
            );
            if (!targetPreOk)
            {
                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
                epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                return false;
            }

            // A candidate-origin relocation for the owner chapter itself (repairing a located
            // original into its canonical path) may legitimately move that chapter's own
            // same-named original; ignore only the owner chapter's missing row path in that case.
            string? movedConflict =
                sourceUsesOwnOrDistinctCandidateGuard
                && targetTargetsOwnOriginal
                && ownerChapterId > 0
                    ? epoch.FindMovedOriginalConflictIgnoringChapter(
                        sourcePath,
                        epochIndex,
                        ownerChapterId,
                        ownerChapterId,
                        operationTargetsOwnOriginal: sourceUsesOwnOrDistinctCandidateGuard
                            && targetTargetsOwnOriginal
                    )
                    : epoch.FindMovedOriginalConflict(
                        sourcePath,
                        epochIndex,
                        ownerChapterId,
                        sourceTargetsOwnOriginal
                    );
            movedConflict ??= epoch.FindMovedOriginalConflict(
                targetPath,
                epochIndex,
                ownerChapterId,
                targetTargetsOwnOriginal
            );
            if (movedConflict is not null)
            {
                logger.LogWarning(
                    "Preserving archive during {Operation}: {Reason}.",
                    operation,
                    movedConflict
                );
                return false;
            }

            // The mutation boundary does not create missing destination parent directories; prepare
            // one only when the containment/identity/existence checks that would allow a move all pass,
            // and remove a directory created by this operation when the move does not complete so a
            // refused relocation leaves no stray directory behind.
            string? targetDirectory = Path.GetDirectoryName(targetPath);
            bool createdTargetDirectory = false;
            if (!string.IsNullOrEmpty(targetDirectory) && !Directory.Exists(targetDirectory))
            {
                bool canPrepareTarget =
                    ArchiveFileSafety.IsStrictlyUnderDirectory(sourcePath, libraryRoot)
                    && ArchiveFileSafety.IsStrictlyUnderDirectory(targetPath, libraryRoot)
                    && File.Exists(sourcePath)
                    && !File.Exists(targetPath)
                    && ArchiveFileSafety.ClassifyPathIdentity(sourcePath, targetPath)
                        == PathIdentity.Different;
                if (canPrepareTarget)
                {
                    try
                    {
                        // The target directory is the first filesystem write of this operation;
                        // mark the held batch as mutated before creating it so a refusal or cleanup
                        // afterwards still publishes a version covering that directory change.
                        epoch.Batch.MarkMutationStarting();
                        Directory.CreateDirectory(targetDirectory);
                        createdTargetDirectory = true;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Failed to prepare destination directory '{TargetDirectory}' for archive move '{SourcePath}' to '{TargetPath}' during {Operation}.",
                            targetDirectory,
                            sourcePath,
                            targetPath,
                            operation
                        );
                        return false;
                    }
                }
            }

            bool moveCompleted = false;
            try
            {
                _testSeams.InvokeBeforeMoveBoundaryValidation();
                ArchiveDecision decision;
                try
                {
                    decision = await ArchiveMutationBoundary.MoveFileWithHeldLibraryGateAsync(
                        epoch.Batch,
                        new GenericFileSystem(),
                        sourcePath,
                        targetPath,
                        libraryRoot,
                        logger,
                        epochIndex,
                        ownerChapterId,
                        sourceTargetsOwnOriginal,
                        cancellationToken,
                        sourceProtection: sourceMode,
                        targetProtection: targetMode,
                        invalidateProtectedOriginals: false
                    );
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    MarkSafetyArtifactsDirty(library, scanCache);
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                    scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
                    throw;
                }
                catch (Exception ex)
                {
                    MarkSafetyArtifactsDirty(library, scanCache);
                    epoch.Poison();
                    scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
                    logger.LogWarning(
                        ex,
                        "Failed to move archive '{SourcePath}' to '{TargetPath}' during {Operation}.",
                        sourcePath,
                        targetPath,
                        operation
                    );
                    return false;
                }

                MarkSafetyArtifactsDirty(library, scanCache);
                if (decision.Action == ArchiveMutationDecision.Proceed)
                {
                    moveCompleted = true;
                    epoch.ApplyFileMove(sourcePath, targetPath);
                    if (
                        ownerChapterId > 0
                        && !epoch.TryMoveChapterPath(ownerChapterId, sourcePath, targetPath)
                    )
                    {
                        epoch.Poison();
                    }

                    scanCache?.ApplySuccessfulFileMove(sourcePath, targetPath);
                    CleanupEmptyDirectoriesAfterGuardedMutation(library, sourcePath, libraryRoot);
                    return true;
                }

                if (decision.Action == ArchiveMutationDecision.Preserve)
                {
                    epoch.Poison();
                    InvalidateSharedOriginalIndex(library, scanCache);
                }
                else
                {
                    epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                }

                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
                logger.LogWarning(
                    "Refusing to move archive '{SourcePath}' to '{TargetPath}' during {Operation}: {Reason}. Preserving both archives.",
                    sourcePath,
                    targetPath,
                    operation,
                    decision.Reason
                );
                return false;
            }
            finally
            {
                if (
                    createdTargetDirectory
                    && !moveCompleted
                    && !string.IsNullOrEmpty(targetDirectory)
                )
                {
                    TryDeleteEmptyDirectoryCreatedByOperation(targetDirectory, libraryRoot, logger);
                }
            }
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }
    }

    private static void TryDeleteEmptyDirectoryCreatedByOperation(
        string directory,
        string? libraryRoot,
        ILogger logger
    )
    {
        EmptyDirectoryCleanup.DeleteIfEmpty(
            directory,
            logger,
            string.IsNullOrWhiteSpace(libraryRoot) ? null : new[] { libraryRoot }
        );
    }

    /// <summary>
    /// Guarded archive deletion through the held-library-gate delete contract
    /// (<see cref="ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync" />), run while the
    /// caller's mutation epoch already holds the library gate. The passed path must be strictly
    /// inside <paramref name="libraryRoot" /> and pass the epoch's protected original index
    /// evaluation plus the moved-original conflict check before the boundary's path gate delete.
    /// </summary>
    private async Task<bool> TryDeleteArchiveGuardedAsync(
        string path,
        string libraryRoot,
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        string operation,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<string?>>? preDeleteRefusalCheckAsync = null
    )
    {
        if (!await EnsureRootAllowsMutationAsync(library, operation, scanCache, cancellationToken))
        {
            return false;
        }

        (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
        if (epochIndex is null || epoch is null)
        {
            logger.LogWarning(
                "Could not delete archive '{Path}' during {Operation}: a fresh complete original archive index under the library mutation gate is unavailable. Preserving it.",
                path,
                operation
            );
            scanCache?.InvalidateFilenameIndexesForPaths(path);
            return false;
        }

        ActivateMutationBatchContext(epoch);
        try
        {
            return await DeleteArchiveWithEpochAsync(
                path,
                libraryRoot,
                library,
                scanCache,
                epoch,
                ownerChapterId,
                operationTargetsOwnOriginal,
                operation,
                cancellationToken,
                preDeleteRefusalCheckAsync
            );
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }
    }

    internal async Task<bool> DeleteArchiveWithEpochAsync(
        string path,
        string libraryRoot,
        Library library,
        LibraryScanCache? scanCache,
        LibraryScanCache.LibraryMutationCommitEpoch epoch,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        string operation,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<string?>>? preDeleteRefusalCheckAsync = null
    )
    {
        OriginalArchiveIndex? currentIndex = epoch.CurrentIndex;
        if (currentIndex is null)
        {
            logger.LogWarning(
                "Could not delete archive '{Path}' during {Operation}: the fresh original archive index is unavailable. Preserving it.",
                path,
                operation
            );
            scanCache?.InvalidateFilenameIndexesForPaths(path);
            return false;
        }

        if (
            !EvaluateOriginalGuard(
                currentIndex,
                path,
                ownerChapterId,
                operationTargetsOwnOriginal,
                operation
            )
        )
        {
            scanCache?.InvalidateFilenameIndexesForPaths(path);
            epoch.InvalidateFilenameMapsForPaths(path);
            return false;
        }

        string? movedConflict = epoch.FindMovedOriginalConflict(
            path,
            currentIndex,
            ownerChapterId,
            operationTargetsOwnOriginal
        );
        if (movedConflict is not null)
        {
            logger.LogWarning(
                "Preserving archive during {Operation}: {Reason}. Path: '{Path}'.",
                operation,
                movedConflict,
                path
            );
            return false;
        }

        if (preDeleteRefusalCheckAsync is not null)
        {
            string? refusalReason = await preDeleteRefusalCheckAsync(cancellationToken);
            if (refusalReason is not null)
            {
                logger.LogWarning(
                    "Preserving archive during {Operation}: {Reason}. Path: '{Path}'.",
                    operation,
                    refusalReason,
                    path
                );
                return false;
            }
        }

        ArchiveDecision decision;
        try
        {
            decision = await ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync(
                epoch.Batch,
                path,
                libraryRoot,
                logger,
                currentIndex,
                ownerChapterId,
                operationTargetsOwnOriginal,
                cancellationToken: cancellationToken,
                invalidateProtectedOriginals: false
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            MarkSafetyArtifactsDirty(library, scanCache);
            epoch.InvalidateFilenameMapsForPaths(path);
            scanCache?.InvalidateFilenameIndexesForPaths(path);
            throw;
        }
        catch (Exception ex)
        {
            MarkSafetyArtifactsDirty(library, scanCache);
            epoch.Poison();
            scanCache?.InvalidateFilenameIndexesForPaths(path);
            logger.LogWarning(
                ex,
                "Could not delete archive '{Path}' during {Operation}. Preserving it.",
                path,
                operation
            );
            return false;
        }

        MarkSafetyArtifactsDirty(library, scanCache);
        if (decision.Action == ArchiveMutationDecision.Proceed)
        {
            scanCache?.ApplySuccessfulFileDelete(path);
            epoch.ApplyFileDelete(path);
            return true;
        }

        if (decision.Action == ArchiveMutationDecision.Preserve)
        {
            epoch.Poison();
        }
        else
        {
            epoch.InvalidateFilenameMapsForPaths(path);
        }

        scanCache?.InvalidateFilenameIndexesForPaths(path);
        logger.LogWarning(
            "Could not delete archive '{Path}' during {Operation}: {Reason}. Preserving it.",
            path,
            operation,
            decision.Reason
        );
        return false;
    }

    /// <summary>
    /// Cheap side-effect-free preflight over archive entry names and image headers. Returns false
    /// only when the archive could be read and every supported image entry already carries the
    /// canonical extension for its detected format; unreadable/non-archive paths return true so the
    /// guarded operation keeps its previous failure handling.
    /// </summary>
    private static bool ArchiveRequiresImageExtensionFix(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return true;
            }

            using ZipArchive archive = ZipFile.OpenRead(path);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string currentExtension = Path.GetExtension(entry.FullName);
                if (!ImageConstants.IsSupportedImageExtension(currentExtension))
                {
                    continue;
                }

                // Read the bounded full ftyp box for AVIF so a compatible brand beyond the old
                // 64-byte sniffing window is detected consistently.
                using Stream entryStream = entry.Open();
                if (ImageConstants.DetectImageFormatFromStream(entryStream) is ImageFormat detected)
                {
                    string detectedExtension = ImageConstants.ToExtension(detected);
                    if (
                        !currentExtension.Equals(
                            detectedExtension,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Guards a cbz image-extension rewrite under the alias-aware chapter write gate and protected
    /// original index; refused or unreadable paths leave the archive untouched.
    /// </summary>
    private async Task<bool> TryFixImageExtensionsGuardedAsync(
        string path,
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        string operation,
        CancellationToken cancellationToken
    )
    {
        // Side-effect-free preflight: a healthy archive must not create a mutation epoch/batch or
        // advance the library mutation version. Unreadable files fall through to the guarded path so
        // the existing failure handling/logging is preserved.
        if (!ArchiveRequiresImageExtensionFix(path))
        {
            return false;
        }

        if (!await EnsureRootAllowsMutationAsync(library, operation, scanCache, cancellationToken))
        {
            return false;
        }

        (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
        if (epochIndex is null || epoch is null)
        {
            logger.LogWarning(
                "Refusing {Operation} for archive '{Path}': a fresh complete original archive index under the library mutation gate is unavailable.",
                operation,
                path
            );
            scanCache?.InvalidateFilenameIndexesForPaths(path);
            return false;
        }

        ActivateMutationBatchContext(epoch);
        try
        {
            bool EvaluatePath(OriginalArchiveIndex currentIndex) =>
                EvaluateOriginalGuard(
                    currentIndex,
                    path,
                    ownerChapterId,
                    operationTargetsOwnOriginal,
                    operation
                );

            if (!EvaluatePath(epochIndex))
            {
                scanCache?.InvalidateFilenameIndexesForPaths(path);
                epoch.InvalidateFilenameMapsForPaths(path);
                return false;
            }

            // Path gate + permit are acquired after the epoch's library gate.
            using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                [path],
                cancellationToken
            );
            using IDisposable permit = ArchiveMutationPermit.CreateScope([path]);
            OriginalArchiveIndex? currentIndex = epoch.CurrentIndex;
            if (currentIndex is null || !EvaluatePath(currentIndex))
            {
                epoch.InvalidateFilenameMapsForPaths(path);
                return false;
            }

            string? movedConflict = epoch.FindMovedOriginalConflict(
                path,
                currentIndex,
                ownerChapterId,
                operationTargetsOwnOriginal
            );
            if (movedConflict is not null)
            {
                logger.LogWarning(
                    "Preserving archive during {Operation}: {Reason}.",
                    operation,
                    movedConflict
                );
                return false;
            }

            try
            {
                epoch.Batch.MarkMutationStarting();
                bool fixedExtensions = cbzConverter.FixImageExtensionsInCbz(path);
                MarkSafetyArtifactsDirty(library, scanCache);
                if (!fixedExtensions)
                {
                    scanCache?.InvalidateFilenameIndexesForPaths(path);
                    epoch.InvalidateFilenameMapsForPaths(path);
                }

                return fixedExtensions;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                MarkSafetyArtifactsDirty(library, scanCache);
                scanCache?.InvalidateFilenameIndexesForPaths(path);
                epoch.Poison();
                throw;
            }
            catch (Exception ex)
            {
                MarkSafetyArtifactsDirty(library, scanCache);
                scanCache?.InvalidateFilenameIndexesForPaths(path);
                epoch.Poison();
                logger.LogWarning(
                    ex,
                    "Failed to fix image extensions in {Operation} archive '{Path}'. Continuing with other checks.",
                    operation,
                    path
                );
                return false;
            }
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }
    }

    /// <summary>
    /// Enqueues a persisted library integrity recovery check when the task queue is available.
    /// Scheduling failures are logged and never turn a preserved state into a successful result.
    /// </summary>
    private async Task TryScheduleIntegrityRecoveryAsync(
        ApplicationDbContext context,
        Library? library,
        CancellationToken cancellationToken
    )
    {
        if (library is null)
        {
            return;
        }

        try
        {
            await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                taskScheduler,
                library,
                logger,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not schedule library integrity recovery for library {LibraryId}.",
                library.Id
            );
        }
    }

    /// <inheritdoc />
    public async Task<bool> CheckIntegrity(
        Chapter chapter,
        IProgress<IntegrityProgress> progress,
        CancellationToken? cancellationToken = null
    )
    {
        progress.Report(
            new IntegrityProgress(null, null, "status", $"Checking {chapter.FileName}")
        );
        bool changed = await CheckIntegrity(chapter, cancellationToken);
        // Signal chapter completion; callers increment when Scope == "chapter"
        progress.Report(
            new IntegrityProgress(null, null, "chapter", $"Checked {chapter.FileName}")
        );
        return changed;
    }

    /// <summary>
    /// Checks metadata and corrects it if necessary.
    /// </summary>
    /// <param name="metadata">The metadata to check.</param>
    /// <param name="expectedSeries">The series title the chapter belongs to.</param>
    /// <param name="corrected">The possibly corrected metadata</param>
    /// <returns><c>true</c> if no changes necessary, <c>false</c> if something has was corrected.</returns>
    private bool CheckMetadata(
        ExtractedMetadata metadata,
        string expectedSeries,
        out ExtractedMetadata corrected
    )
    {
        var correctedMetadata = metadata.CheckAndCorrect();
        if (!string.Equals(correctedMetadata.Series, expectedSeries, StringComparison.Ordinal))
        {
            correctedMetadata = correctedMetadata with { Series = expectedSeries };
        }

        if (correctedMetadata != metadata)
        {
            corrected = correctedMetadata;
            return false;
        }

        corrected = metadata;
        return true;
    }

    private async Task<ExtractedMetadata?> TryReadMetadataAsync(string? filePath)
    {
        (ExtractedMetadata? metadata, _) = await TryReadMetadataDetailedAsync(filePath);
        return metadata;
    }

    /// <summary>
    /// Reads archive metadata and distinguishes a readable archive (including one whose
    /// <c>ComicInfo.xml</c> is legitimately absent, which the real reader reports as empty
    /// metadata) from a corrupt/unreadable one (null task/result or exception).
    /// </summary>
    private async Task<(ExtractedMetadata? Metadata, bool Failed)> TryReadMetadataDetailedAsync(
        string? filePath
    )
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return (null, true);
        }

        try
        {
            Task<ExtractedMetadata>? readTask =
                metadataHandling.GetSeriesAndTitleFromComicInfoAsync(filePath);
            if (readTask is null)
            {
                logger.LogDebug(
                    "Could not read metadata from {Path}: the metadata reader returned no task.",
                    filePath
                );
                return (null, true);
            }

            ExtractedMetadata? metadata = await readTask;
            if (metadata is null)
            {
                logger.LogDebug(
                    "Could not read metadata from {Path}: the metadata reader returned no metadata.",
                    filePath
                );
                return (null, true);
            }

            return (metadata, false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read metadata from {Path}.", filePath);
            return (null, true);
        }
    }

    /// <summary>
    /// Ensures the archive at <paramref name="filePath"/> has the expected series metadata and a
    /// corrected chapter number via the structured mutation boundary under the root mutation policy
    /// and protected original archive index. Returns the structured result so callers never treat a
    /// failed metadata read/write as success; a refusal leaves the archive untouched.
    /// </summary>
    private async Task<MetadataEnsureResult> EnsureArchiveMetadataAsync(
        string? filePath,
        string expectedSeries,
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            return MetadataEnsureResult.Failed(
                $"the archive path '{filePath}' does not exist or is invalid"
            );
        }

        if (
            !await EnsureRootAllowsMutationAsync(
                library,
                "metadata write",
                scanCache,
                cancellationToken
            )
        )
        {
            return MetadataEnsureResult.Failed(
                "the library root mutation policy refused the metadata write"
            );
        }

        (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
        if (epochIndex is null || epoch is null)
        {
            return MetadataEnsureResult.Failed(
                $"the archive '{filePath}' was refused by original archive protection because a fresh complete original archive index is unavailable"
            );
        }

        ActivateMutationBatchContext(epoch);
        try
        {
            bool EvaluatePath(OriginalArchiveIndex currentIndex) =>
                EvaluateOriginalGuard(
                    currentIndex,
                    filePath,
                    ownerChapterId,
                    operationTargetsOwnOriginal,
                    "metadata write"
                );

            if (!EvaluatePath(epochIndex))
            {
                scanCache?.InvalidateFilenameIndexesForPaths(filePath);
                epoch.InvalidateFilenameMapsForPaths(filePath);
                return MetadataEnsureResult.Failed(
                    $"the archive '{filePath}' was refused by original archive protection"
                );
            }

            // Path gate + permit are acquired after the epoch's library gate; the boundary's
            // nested metadata call is permit-aware so it reuses the held permit.
            using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                [filePath],
                cancellationToken
            );
            using IDisposable permit = ArchiveMutationPermit.CreateScope([filePath]);
            OriginalArchiveIndex? currentIndex = epoch.CurrentIndex;
            if (currentIndex is null)
            {
                return MetadataEnsureResult.Failed(
                    $"the archive '{filePath}' was refused by original archive protection because the fresh original archive index became unavailable"
                );
            }

            if (!EvaluatePath(currentIndex))
            {
                return MetadataEnsureResult.Failed(
                    $"the archive '{filePath}' was refused by original archive protection"
                );
            }

            string? movedConflict = epoch.FindMovedOriginalConflict(
                filePath,
                currentIndex,
                ownerChapterId,
                operationTargetsOwnOriginal
            );
            if (movedConflict is not null)
            {
                logger.LogWarning(
                    "Preserving archive '{Path}' during metadata write: {Reason}.",
                    filePath,
                    movedConflict
                );
                scanCache?.InvalidateFilenameIndexesForPaths(filePath);
                epoch.InvalidateFilenameMapsForPaths(filePath);
                return MetadataEnsureResult.Failed(movedConflict);
            }

            MetadataEnsureResult metadataResult =
                await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                    metadataHandling,
                    logger,
                    filePath,
                    expectedSeries,
                    cancellationToken,
                    protectedOriginals: currentIndex,
                    ownerChapterId: ownerChapterId,
                    operationTargetsOwnOriginal: operationTargetsOwnOriginal,
                    libraryRoots: GetDistinctConfiguredLibraryRoots(library),
                    heldLibraryMutationBatch: epoch.Batch
                );

            MarkSafetyArtifactsDirty(library, scanCache);
            if (!metadataResult.IsSatisfied)
            {
                scanCache?.InvalidateFilenameIndexesForPaths(filePath);
                if (epoch.Batch.MutationStarted)
                {
                    epoch.Poison();
                }
                else
                {
                    epoch.InvalidateFilenameMapsForPaths(filePath);
                }
            }

            return metadataResult;
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }
    }

    internal async Task<bool> PagesEqualSafeAsync(string? originalPath, string? upscaledPath)
    {
        if (
            string.IsNullOrEmpty(originalPath)
            || string.IsNullOrEmpty(upscaledPath)
            || ArchiveFileSafety.MayReferToSamePath(originalPath, upscaledPath)
        )
        {
            logger.LogWarning(
                "Refusing to compare archive '{UpscaledPath}' against '{OriginalPath}' because the paths are missing, identical or the same physical file.",
                upscaledPath,
                originalPath
            );
            return false;
        }

        try
        {
            Task<bool>? compareTask = metadataHandling.PagesEqualAsync(originalPath, upscaledPath);
            if (compareTask is null)
            {
                return false;
            }

            return await compareTask;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to compare page sets of {OriginalPath} and {UpscaledPath}.",
                originalPath,
                upscaledPath
            );
            return false;
        }
    }

    /// <summary>
    /// Healthy-path page-set comparison. When both archives open as zips the comparison runs on
    /// the single-open inspections — reusing the original's inspection from the original phase
    /// when one is available — so neither archive is reopened for the comparison. Any unreadable
    /// side falls back to the previous metadata-service comparison, which keeps its exact
    /// refusal, logging and failure semantics.
    /// </summary>
    private async Task<bool> PagesEqualForHealthCheckAsync(
        string? originalPath,
        string? upscaledPath,
        ArchiveInspection upscaledInspection,
        ArchiveInspection? originalInspection,
        CancellationToken cancellationToken
    )
    {
        if (
            !upscaledInspection.Opened
            || string.IsNullOrEmpty(originalPath)
            || string.IsNullOrEmpty(upscaledPath)
            || ArchiveFileSafety.MayReferToSamePath(originalPath, upscaledPath)
        )
        {
            return await PagesEqualSafeAsync(originalPath, upscaledPath);
        }

        ArchiveInspection original = originalInspection is { Opened: true }
            ? originalInspection
            : await _archiveInspector.InspectAsync(
                originalPath,
                sniffImageFormats: false,
                cancellationToken
            );
        if (!original.Opened)
        {
            return await PagesEqualSafeAsync(originalPath, upscaledPath);
        }

        // Mirrors PagesEqualAsync for two existing archives: two archives without any pages are
        // not "equal" (the service only reports equality when neither file exists), differing
        // counts are not equal, and otherwise the ordered name lists must match.
        if (original.PageNames.Count == 0 && upscaledInspection.PageNames.Count == 0)
        {
            return false;
        }

        return original.PageNames.Count == upscaledInspection.PageNames.Count
            && original.PageNames.SequenceEqual(upscaledInspection.PageNames);
    }

    /// <summary>
    /// Healthy-path upscaled metadata read: answers from the single-open inspection when the
    /// archive opened, distinguishing a corrupt ComicInfo source exactly like
    /// <see cref="TryReadMetadataDetailedAsync" /> does; otherwise falls back to the previous
    /// per-service read.
    /// </summary>
    private async Task<(
        ExtractedMetadata? Metadata,
        bool Failed
    )> TryReadUpscaledMetadataForHealthCheckAsync(ArchiveInspection inspection, string? filePath)
    {
        if (!inspection.Opened)
        {
            return await TryReadMetadataDetailedAsync(filePath);
        }

        if (inspection.ComicInfoStatus == ArchiveComicInfoStatus.Corrupt)
        {
            logger.LogDebug(
                inspection.ComicInfoException,
                "Could not read metadata from {Path}.",
                filePath
            );
            return (null, true);
        }

        return (inspection.Metadata, false);
    }

    internal sealed class MangaOwnedTitleSet
    {
        public HashSet<string> SeriesTitles { get; } = new(StringComparer.Ordinal);
        public HashSet<string> TitleDirectories { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Library-wide title/directory ownership facts computed once per library per scan from the
    /// cached library graph. Per-manga own sets are stored alongside counts of how many mangas
    /// carry each title/directory, so a candidate can be checked as "owned by another manga" by
    /// subtracting the current manga's contribution instead of iterating all series.
    /// </summary>
    internal sealed class CandidateOwnershipTitleSnapshot
    {
        public Dictionary<string, int> SeriesTitleMangaCounts { get; } =
            new(StringComparer.Ordinal);
        public Dictionary<string, int> TitleDirectoryMangaCounts { get; } =
            new(StringComparer.Ordinal);
        public Dictionary<int, MangaOwnedTitleSet> MangaOwnedTitles { get; } = new();

        public bool IsTitleOwnedByOther(string title, int excludedMangaId)
        {
            if (!SeriesTitleMangaCounts.TryGetValue(title, out int count))
            {
                return false;
            }

            if (
                excludedMangaId != 0
                && MangaOwnedTitles.TryGetValue(excludedMangaId, out MangaOwnedTitleSet? owned)
                && owned.SeriesTitles.Contains(title)
            )
            {
                count--;
            }

            return count > 0;
        }

        public bool IsDirectoryOwnedByOther(string directory, int excludedMangaId)
        {
            if (!TitleDirectoryMangaCounts.TryGetValue(directory, out int count))
            {
                return false;
            }

            if (
                excludedMangaId != 0
                && MangaOwnedTitles.TryGetValue(excludedMangaId, out MangaOwnedTitleSet? owned)
                && owned.TitleDirectories.Contains(directory)
            )
            {
                count--;
            }

            return count > 0;
        }
    }

    internal sealed class CandidateOwnershipContext
    {
        public required string NotRoot { get; init; }
        public required HashSet<string> OwnSeriesTitles { get; init; }
        public required HashSet<string> OwnTitleDirectories { get; init; }
        public HashSet<string> OtherSeriesTitles { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> OtherTitleDirectories { get; init; } = new(StringComparer.Ordinal);
        public OriginalArchiveIndex? Index { get; init; }
        public CandidateOwnershipTitleSnapshot? TitleSnapshot { get; init; }
        public int ExcludedMangaIdForOther { get; init; }

        public bool IsUnverifiable { get; init; }
        public string? UnverifiableReason { get; init; }

        public bool IsSeriesTitleOwnedByOther(string title)
        {
            CandidateOwnershipTitleSnapshot? snapshot = TitleSnapshot;
            return snapshot is not null
                ? snapshot.IsTitleOwnedByOther(title, ExcludedMangaIdForOther)
                : OtherSeriesTitles.Contains(title);
        }

        public bool IsDirectoryOwnedByOther(string directory, string? firstSegment)
        {
            CandidateOwnershipTitleSnapshot? snapshot = TitleSnapshot;
            if (snapshot is null)
            {
                return OwnsTitleDirectory(directory, firstSegment, OtherTitleDirectories);
            }

            return snapshot.IsDirectoryOwnedByOther(directory, ExcludedMangaIdForOther)
                || (
                    firstSegment is not null
                    && snapshot.IsDirectoryOwnedByOther(firstSegment, ExcludedMangaIdForOther)
                );
        }
    }

    internal enum CandidateOwnershipRejection
    {
        None,
        OtherChapterOriginal,
        ConflictingOwnership,
        NotOwned,
        IndexUnverifiable,
    }

    internal sealed record CandidateOwnershipResult(
        bool IsOwned,
        CandidateOwnershipRejection Rejection,
        string CandidateDirectory,
        string MetadataSeries,
        string? UnverifiableReason = null
    );

    /// <summary>
    /// Returns true when <paramref name="upscaledFullPath"/> is lexically or physically the same
    /// file as any original archive in the library: the current chapter's row or canonical title
    /// paths, another chapter's original archive path, or any file that resolves under the
    /// not-upscaled library root (for example through a symlinked directory or file alias).
    /// Conservatively returns true when the paths cannot be resolved, so a deletion is never
    /// authorized on an unverifiable alias.
    /// </summary>
    private async Task<bool> IsUpscaledArchiveAliasOfOriginal(
        ApplicationDbContext context,
        Library library,
        Chapter chapter,
        string upscaledFullPath,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        try
        {
            bool candidateNormalized = false;
            bool candidateResolved = false;
            string normalizedCandidate = string.Empty;
            string resolvedCandidate = string.Empty;
            try
            {
                candidateNormalized = PhysicalPathResolver.TryNormalizeFullPath(
                    upscaledFullPath,
                    out normalizedCandidate
                );
                if (candidateNormalized)
                {
                    candidateResolved = PhysicalPathResolver.TryResolvePhysicalPath(
                        upscaledFullPath,
                        out resolvedCandidate
                    );
                }
            }
            catch
            {
                candidateNormalized = false;
                candidateResolved = false;
                normalizedCandidate = string.Empty;
                resolvedCandidate = string.Empty;
            }

            string? currentOriginalPath = null;
            try
            {
                currentOriginalPath = chapter.NotUpscaledFullPath;
            }
            catch
            {
                // Navigation properties may not be populated; the explicit paths below still apply.
            }

            if (
                IsSameOrAliasPathPrecomputed(
                    upscaledFullPath,
                    candidateNormalized,
                    normalizedCandidate,
                    candidateResolved,
                    resolvedCandidate,
                    currentOriginalPath
                )
            )
            {
                return true;
            }

            IReadOnlyCollection<string> mangaTitles =
                chapter.Manga != null
                    ? await GetOwnedSeriesTitlesAsync(
                        context,
                        chapter.Manga,
                        logger,
                        cancellationToken,
                        scanCache,
                        library: library
                    )
                    : Array.Empty<string>();

            if (!string.IsNullOrEmpty(library.NotUpscaledLibraryPath))
            {
                if (!string.IsNullOrEmpty(chapter.FileName) && mangaTitles.Count > 0)
                {
                    foreach (string title in mangaTitles)
                    {
                        if (string.IsNullOrEmpty(title))
                        {
                            continue;
                        }

                        string canonicalOriginal = Path.Combine(
                            library.NotUpscaledLibraryPath,
                            ChapterArchivePath.Relative(title, chapter.FileName)
                        );
                        if (
                            IsSameOrAliasPathPrecomputed(
                                upscaledFullPath,
                                candidateNormalized,
                                normalizedCandidate,
                                candidateResolved,
                                resolvedCandidate,
                                canonicalOriginal
                            )
                        )
                        {
                            return true;
                        }
                    }
                }

                ResolvedLibraryRoots roots = scanCache?.GetResolvedLibraryRoots(library)
                    ?? LibraryScanCache.ComputeResolvedLibraryRoots(library);
                string? resolvedUpscaled =
                    candidateResolved ? resolvedCandidate
                    : candidateNormalized ? normalizedCandidate
                    : upscaledFullPath;
                // A legitimate layout may nest the upscaled root inside the not-upscaled root
                // (e.g. orig=/lib, upscaled=/lib/upscaled). Files that resolve inside the
                // configured upscaled root are not originals merely because that root sits under
                // the not-upscaled root; only aliases equal to or outside the upscaled root fall
                // back to the conservative under-root check.
                bool underUpscaledRoot =
                    roots.ResolvedUpscaledRoot is not null
                    && !roots.NotUpscaledRootSameOrUnderUpscaledRoot
                    && ArchiveFileSafety.IsSameOrUnderResolvedDirectory(
                        resolvedUpscaled,
                        roots.ResolvedUpscaledRoot
                    );

                if (
                    !underUpscaledRoot
                    && ArchiveFileSafety.IsSameOrUnderResolvedDirectory(
                        resolvedUpscaled,
                        roots.ResolvedNotUpscaledRoot
                    )
                )
                {
                    return true;
                }
            }

            OriginalArchiveIndex index = await GetOriginalArchiveIndexAsync(
                context,
                library,
                cancellationToken,
                scanCache
            );
            ArchiveDecision indexDecision = index.Evaluate(
                upscaledFullPath,
                chapter.Id,
                operationTargetsOwnOriginal: false,
                logger
            );
            return indexDecision.Action != ArchiveMutationDecision.Proceed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not verify whether upscaled archive '{UpscaledPath}' is an original archive; refusing to delete it.",
                upscaledFullPath
            );
            return true;
        }
    }

    private async Task<bool> ShouldRefuseUpscaledArchiveAsOriginalAliasAsync(
        ApplicationDbContext context,
        Chapter chapter,
        string? upscaledPath,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        if (string.IsNullOrEmpty(upscaledPath))
        {
            return false;
        }

        Library? library = chapter.Manga?.Library;
        if (library is null)
        {
            // Without the owning library the original archive paths cannot be resolved; fail closed.
            return true;
        }

        return await IsUpscaledArchiveAliasOfOriginal(
            context,
            library,
            chapter,
            upscaledPath,
            cancellationToken,
            scanCache
        );
    }

    /// <summary>
    /// Fail-closed "may be the same path" check backed by
    /// <see cref="ArchiveFileSafety.MayReferToSamePath" />: true unless the paths are proven distinct
    /// directory entries, so <see cref="PathIdentity.Same" />, <see cref="PathIdentity.PossibleAlias" />
    /// and <see cref="PathIdentity.Unknown" /> all count as aliases. Empty inputs return false;
    /// inspection failures return true so a deletion is never authorized on an unverifiable alias.
    /// </summary>
    internal static bool IsSameOrAliasPath(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
        {
            return false;
        }

        try
        {
            return ArchiveFileSafety.MayReferToSamePath(left, right);
        }
        catch
        {
            // Unverifiable paths are treated as a possible alias so a deletion is never authorized.
            return true;
        }
    }

    internal async Task<CandidateOwnershipContext> LoadCandidateOwnershipContextAsync(
        ApplicationDbContext context,
        Library library,
        Manga? manga,
        IReadOnlyCollection<string> mangaTitles,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        CandidateOwnershipTitleSnapshot titleSnapshot;
        if (scanCache is not null)
        {
            titleSnapshot = await scanCache.GetCandidateOwnershipTitleSnapshotAsync(
                context,
                library,
                _counters,
                cancellationToken
            );
        }
        else
        {
            List<Manga> libraryMangas = await GetLibraryGraphAsync(
                context,
                library,
                scanCache,
                cancellationToken
            );
            titleSnapshot = LibraryScanCache.BuildCandidateOwnershipTitleSnapshot(libraryMangas);
            _counters.IncrementOwnershipSnapshotBuild();
        }

        OriginalArchiveIndex index = await GetOriginalArchiveIndexAsync(
            context,
            library,
            cancellationToken,
            scanCache
        );
        if (!IsUsableOriginalIndex(index))
        {
            string reason = DescribeUnusableOriginalIndex(index);
            logger.LogWarning(
                "Cannot verify candidate ownership for library {LibraryName}: {Reason}. Treating original archive candidates as unverifiable and preserving all files and rows.",
                library.Name,
                reason
            );
            return CreateCandidateOwnershipContext(
                library,
                manga,
                mangaTitles,
                titleSnapshot,
                index: null,
                unverifiableReason: reason
            );
        }

        return CreateCandidateOwnershipContext(
            library,
            manga,
            mangaTitles,
            titleSnapshot,
            index,
            unverifiableReason: null
        );
    }

    internal static CandidateOwnershipContext CreateCandidateOwnershipContext(
        Library library,
        Manga? manga,
        IReadOnlyCollection<string> mangaTitles,
        CandidateOwnershipTitleSnapshot titleSnapshot,
        OriginalArchiveIndex? index,
        string? unverifiableReason
    )
    {
        string notRoot = library.NotUpscaledLibraryPath;
        var ownSeriesTitles = new HashSet<string>(StringComparer.Ordinal);
        var ownTitleDirectories = new HashSet<string>(StringComparer.Ordinal);
        void AddOwnTitle(string? title)
        {
            if (string.IsNullOrEmpty(title))
            {
                return;
            }

            ownSeriesTitles.Add(title);
            ownTitleDirectories.Add(PathEscaper.EscapeDirectoryName(title));
            ownTitleDirectories.Add(title);
        }

        foreach (string title in mangaTitles)
        {
            AddOwnTitle(title);
        }

        if (manga != null)
        {
            foreach (string title in EnumerateMangaTitles(manga))
            {
                AddOwnTitle(title);
            }
        }

        int currentMangaId = manga != null && manga.Id != 0 ? manga.Id : 0;
        MangaOwnedTitleSet? ownGraphSet = null;
        bool currentMangaInGraph =
            currentMangaId != 0
            && titleSnapshot.MangaOwnedTitles.TryGetValue(currentMangaId, out ownGraphSet);
        if (currentMangaInGraph && ownGraphSet is not null)
        {
            foreach (string title in ownGraphSet.SeriesTitles)
            {
                AddOwnTitle(title);
            }
        }

        bool unverifiable = unverifiableReason is not null || index is null;
        return new CandidateOwnershipContext
        {
            NotRoot = notRoot,
            OwnSeriesTitles = ownSeriesTitles,
            OwnTitleDirectories = ownTitleDirectories,
            OtherSeriesTitles = new HashSet<string>(StringComparer.Ordinal),
            OtherTitleDirectories = new HashSet<string>(StringComparer.Ordinal),
            Index = unverifiable ? null : index,
            TitleSnapshot = titleSnapshot,
            ExcludedMangaIdForOther = currentMangaInGraph ? currentMangaId : 0,
            IsUnverifiable = unverifiable,
            UnverifiableReason = unverifiableReason,
        };
    }

    private static bool OwnsTitleDirectory(
        string directory,
        string? firstSegment,
        HashSet<string> directories
    ) =>
        directories.Contains(directory)
        || (firstSegment != null && directories.Contains(firstSegment));

    internal async Task<CandidateOwnershipResult> EvaluateCandidateOwnershipAsync(
        CandidateOwnershipContext ownership,
        string candidatePath,
        string candidateRelative,
        int? excludedChapterId
    )
    {
        string candidateDirectory = Path.GetDirectoryName(candidateRelative) ?? string.Empty;
        if (ownership.IsUnverifiable || ownership.Index is null)
        {
            return new CandidateOwnershipResult(
                false,
                CandidateOwnershipRejection.IndexUnverifiable,
                candidateDirectory,
                string.Empty,
                ownership.UnverifiableReason
            );
        }

        string? candidateFirstSegment = LibraryIntegrityFileOperations.GetFirstDirectorySegment(
            candidateRelative
        );

        OriginalAliasResult aliasResult = ownership.Index.FindSameOrAliasPath(
            candidatePath,
            excludedChapterId
        );
        if (aliasResult.Status == OriginalAliasStatus.Unverifiable)
        {
            return new CandidateOwnershipResult(
                false,
                CandidateOwnershipRejection.IndexUnverifiable,
                candidateDirectory,
                string.Empty,
                aliasResult.UnverifiableReason ?? ownership.UnverifiableReason
            );
        }

        bool otherChapterOriginal = aliasResult.Status == OriginalAliasStatus.Match;

        bool directoryOwnedByOther = ownership.IsDirectoryOwnedByOther(
            candidateDirectory,
            candidateFirstSegment
        );
        bool directoryOwnedByCurrent = OwnsTitleDirectory(
            candidateDirectory,
            candidateFirstSegment,
            ownership.OwnTitleDirectories
        );

        ExtractedMetadata? candidateMetadata = await TryReadMetadataAsync(candidatePath);
        string candidateSeries = candidateMetadata?.Series ?? string.Empty;
        bool hasMetadataSeries = !string.IsNullOrEmpty(candidateSeries);
        bool metadataOwnedByOther =
            hasMetadataSeries && ownership.IsSeriesTitleOwnedByOther(candidateSeries);
        bool metadataOwnedByCurrent =
            hasMetadataSeries && ownership.OwnSeriesTitles.Contains(candidateSeries);

        if (otherChapterOriginal)
        {
            return new CandidateOwnershipResult(
                false,
                CandidateOwnershipRejection.OtherChapterOriginal,
                candidateDirectory,
                candidateSeries
            );
        }

        if (
            directoryOwnedByOther
            || metadataOwnedByOther
            || (directoryOwnedByCurrent && hasMetadataSeries && !metadataOwnedByCurrent)
        )
        {
            return new CandidateOwnershipResult(
                false,
                CandidateOwnershipRejection.ConflictingOwnership,
                candidateDirectory,
                candidateSeries
            );
        }

        if (!directoryOwnedByCurrent && !metadataOwnedByCurrent)
        {
            return new CandidateOwnershipResult(
                false,
                CandidateOwnershipRejection.NotOwned,
                candidateDirectory,
                candidateSeries
            );
        }

        return new CandidateOwnershipResult(
            true,
            CandidateOwnershipRejection.None,
            candidateDirectory,
            candidateSeries
        );
    }

    internal async Task<(
        CandidateOwnershipContext Ownership,
        CandidateOwnershipResult Result
    )> EvaluateCandidateOwnershipWithFreshIndexAsync(
        ApplicationDbContext context,
        Library library,
        Manga manga,
        IReadOnlyCollection<string> mangaTitles,
        CandidateOwnershipContext ownership,
        string candidatePath,
        string candidateRelative,
        int? excludedChapterId,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache
    )
    {
        for (int attempt = 0; ; attempt++)
        {
            CandidateOwnershipResult result = await EvaluateCandidateOwnershipAsync(
                ownership,
                candidatePath,
                candidateRelative,
                excludedChapterId
            );
            bool ownershipIsStale =
                ownership.Index?.IsStale == true
                || (
                    ownership.IsUnverifiable
                    && ownership.UnverifiableReason?.Contains(
                        "stale",
                        StringComparison.OrdinalIgnoreCase
                    ) == true
                )
                || (
                    result.UnverifiableReason?.Contains("stale", StringComparison.OrdinalIgnoreCase)
                    == true
                );
            if (!ownershipIsStale)
            {
                return (ownership, result);
            }

            if (attempt + 1 >= MaxOriginalIndexRefreshAttempts)
            {
                return (
                    ownership,
                    new CandidateOwnershipResult(
                        false,
                        CandidateOwnershipRejection.IndexUnverifiable,
                        result.CandidateDirectory,
                        string.Empty,
                        "the original archive index is stale because the library changed after it was loaded"
                    )
                );
            }

            ownership = await LoadCandidateOwnershipContextAsync(
                context,
                library,
                manga,
                mangaTitles,
                cancellationToken,
                scanCache
            );
        }
    }

    private async Task<IntegrityCheckResult> CheckOriginalIntegrity(
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null,
        ChapterArchiveInspectionSlot? inspectionSlot = null
    )
    {
        return await CheckOriginalIntegrity(
            dbContext,
            chapter,
            cancellationToken,
            scanCache,
            inspectionSlot
        );
    }

    private async Task<IntegrityCheckResult> CheckOriginalIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null,
        ChapterArchiveInspectionSlot? inspectionSlot = null,
        ChapterRowGuard? rowGuard = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        Library library = chapter.Manga.Library;
        IReadOnlyCollection<string> mangaTitles = await GetOwnedSeriesTitlesAsync(
            context,
            chapter.Manga,
            logger,
            ct,
            scanCache,
            library: library
        );

        var (originalOutcome, originalChanged) = await ReconcileChapterOriginalFileAsync(
            context,
            library,
            chapter.Manga,
            chapter,
            mangaTitles,
            orphanOriginalRelativePath: null,
            orphanUpscaledSourcePath: null,
            groupFileName: null,
            uniqueFileNameMatch: false,
            associationConfident: true,
            scanCache,
            ct,
            rowGuard
        );

        if (originalOutcome == OriginalFileOutcome.Ambiguous)
        {
            logger.LogWarning(
                "Original chapter file {chapterFileName} ({chapterId}) of {seriesTitle} could not be located unambiguously. Leaving the chapter and its files untouched.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            return IntegrityCheckResult.Invalid;
        }

        if (originalOutcome == OriginalFileOutcome.Unverified)
        {
            logger.LogWarning(
                "Original chapter file {chapterFileName} ({chapterId}) of {seriesTitle} could not be verified as owned by this series. Leaving the chapter and its files untouched.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            return IntegrityCheckResult.Invalid;
        }

        if (originalOutcome == OriginalFileOutcome.Missing)
        {
            // Defensive re-check: an unresolvable directory entry (dangling/looping symlink or
            // inaccessible entry) at the row path is unverified, never missing. The actual row
            // removal/upscaled deletion is deferred to CommitPendingMissingChaptersAsync, which
            // re-validates every intent against a fresh library-wide view under one mutation epoch.
            string? rowOriginalPath = null;
            try
            {
                rowOriginalPath = Path.Combine(
                    library.NotUpscaledLibraryPath,
                    chapter.RelativePath
                );
            }
            catch
            {
                // An unconstructable path cannot be proven absent; handled below.
            }

            if (
                !string.IsNullOrEmpty(rowOriginalPath)
                && (
                    ArchiveFileSafety.IsExistingDirectoryEntryOrLink(rowOriginalPath)
                    || ArchiveFileSafety.IsUnresolvableLinkEntry(rowOriginalPath)
                )
            )
            {
                logger.LogWarning(
                    "Refusing to remove chapter {chapterFileName} ({chapterId}) of {seriesTitle} because its original path '{OldPath}' has an entry or link that could not be verified as a regular file (dangling/looping symlink or inaccessible entry). Preserving the row, its files and any upscaled archive.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle,
                    rowOriginalPath
                );
                return IntegrityCheckResult.Invalid;
            }

            int intentMangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
            if (scanCache is not null)
            {
                scanCache.RecordMissingChapter(
                    chapter.Id,
                    intentMangaId,
                    chapter.RelativePath,
                    chapter.FileName,
                    chapter.IsUpscaled
                );
            }

            return IntegrityCheckResult.Missing;
        }

        // Best-effort one-time ChapterPage indexing for verified original archives; skips opening
        // the CBZ when all healthy rows already have PerceptualHash, ContentHash and
        // CoarseDescriptor (so legacy pages missing the coarse dense descriptor get re-indexed).
        if (pageIndexingService is not null)
        {
            string verifiedOriginalPath = ChapterArchivePath.In(
                chapter,
                library.NotUpscaledLibraryPath
            );
            await pageIndexingService.IndexChapterIfMissingHashesAsync(
                chapter.Id,
                verifiedOriginalPath,
                ct
            );
        }

        // One open answers both the extension preflight and the metadata read for a readable
        // archive; unreadable paths keep their previous per-service reads and logging.
        ArchiveInspection originalInspection = await _archiveInspector.InspectAsync(
            chapter.NotUpscaledFullPath,
            sniffImageFormats: _fixImageExtensions,
            ct
        );
        if (inspectionSlot is not null)
        {
            inspectionSlot.Original = originalInspection;
        }

        // Fix image extensions if needed and enabled in configuration
        bool extensionsFixed = false;
        bool requiresImageExtensionFix = originalInspection.Opened
            ? originalInspection.RequiresImageExtensionFix
            : ArchiveRequiresImageExtensionFix(chapter.NotUpscaledFullPath);
        if (_fixImageExtensions && requiresImageExtensionFix)
        {
            try
            {
                if (
                    await TryFixImageExtensionsGuardedAsync(
                        chapter.NotUpscaledFullPath,
                        context,
                        library,
                        scanCache,
                        chapter.Id,
                        operationTargetsOwnOriginal: true,
                        "original chapter",
                        ct
                    )
                )
                {
                    logger.LogInformation(
                        "Fixed image file extensions in original chapter {chapterFileName} ({chapterId}) of {seriesTitle}.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                    extensionsFixed = true;
                    if (pageIndexingService is not null)
                    {
                        await pageIndexingService.IndexChapterAsync(
                            chapter.Id,
                            chapter.NotUpscaledFullPath,
                            ct
                        );
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to fix image extensions in original chapter {chapterFileName} ({chapterId}) of {seriesTitle}. Continuing with other checks.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
            }
        }

        ExtractedMetadata? metadata;
        if (originalInspection.Opened)
        {
            if (originalInspection.ComicInfoStatus == ArchiveComicInfoStatus.Corrupt)
            {
                logger.LogWarning(
                    originalInspection.ComicInfoException,
                    "Failed to read metadata of original chapter {chapterFileName} ({chapterId}) of {seriesTitle}; treating the chapter as invalid.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                return IntegrityCheckResult.Invalid;
            }

            metadata = originalInspection.Metadata;
            if (metadata is null)
            {
                logger.LogWarning(
                    "Metadata reader returned no metadata for original chapter {chapterFileName} ({chapterId}) of {seriesTitle}; treating the chapter as invalid.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                return IntegrityCheckResult.Invalid;
            }
        }
        else
        {
            try
            {
                Task<ExtractedMetadata>? metadataTask =
                    metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
                        chapter.NotUpscaledFullPath
                    );
                if (metadataTask is null)
                {
                    logger.LogWarning(
                        "Could not read metadata of original chapter {chapterFileName} ({chapterId}) of {seriesTitle}; treating the chapter as invalid.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                    return IntegrityCheckResult.Invalid;
                }

                metadata = await metadataTask;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to read metadata of original chapter {chapterFileName} ({chapterId}) of {seriesTitle}; treating the chapter as invalid.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                return IntegrityCheckResult.Invalid;
            }

            if (metadata is null)
            {
                logger.LogWarning(
                    "Metadata reader returned no metadata for original chapter {chapterFileName} ({chapterId}) of {seriesTitle}; treating the chapter as invalid.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                return IntegrityCheckResult.Invalid;
            }
        }

        // Check if split detection is needed
        if (
            chapter.Manga?.Library?.StripDetectionMode is { } mode
            && mode != Shared.Data.Analysis.StripDetectionMode.None
        )
        {
            if (await splitProcessingCoordinator.ShouldProcessAsync(chapter.Id, mode, context, ct))
            {
                await splitProcessingCoordinator.EnqueueDetectionAsync(chapter.Id, context, ct);
            }
        }

        // Check split integrity
        var splitIntegrityResult = await CheckSplitIntegrity(context, chapter, ct);
        if (splitIntegrityResult != IntegrityCheckResult.Ok)
        {
            return splitIntegrityResult;
        }

        if (
            !CheckMetadata(
                metadata,
                chapter.Manga?.PrimaryTitle ?? string.Empty,
                out var correctedMetadata
            )
        )
        {
            logger.LogWarning(
                "Metadata of chapter {chapterFileName} ({chapterId}) of {seriesTitle} is incorrect. Correcting.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga?.PrimaryTitle
            );
            MetadataEnsureResult metadataResult = await EnsureArchiveMetadataAsync(
                chapter.NotUpscaledFullPath,
                chapter.Manga?.PrimaryTitle ?? string.Empty,
                context,
                library,
                scanCache,
                chapter.Id,
                operationTargetsOwnOriginal: true,
                ct
            );
            if (!metadataResult.IsSatisfied)
            {
                logger.LogWarning(
                    "Could not correct metadata of original chapter {chapterFileName} ({chapterId}) of {seriesTitle}: {Reason}. Preserving the archive and reporting the chapter as invalid.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga?.PrimaryTitle,
                    metadataResult.Reason
                );
                return IntegrityCheckResult.Invalid;
            }

            return IntegrityCheckResult.Corrected;
        }

        return originalChanged || extensionsFixed
            ? IntegrityCheckResult.Corrected
            : IntegrityCheckResult.Ok;
    }

    private enum OriginalFileOutcome
    {
        Ok,
        Missing,
        Ambiguous,
        Unverified,
    }

    /// <summary>
    /// Repairs a chapter's original archive path (path/title mismatch, stranded archive under an old
    /// title directory, row pointing at a moved archive) without deleting the only original copy.
    /// </summary>
    private async Task<(
        OriginalFileOutcome Outcome,
        bool Changed
    )> ReconcileChapterOriginalFileAsync(
        ApplicationDbContext context,
        Library library,
        Manga manga,
        Chapter chapter,
        IReadOnlyCollection<string> mangaTitles,
        string? orphanOriginalRelativePath,
        string? orphanUpscaledSourcePath,
        string? groupFileName,
        bool uniqueFileNameMatch,
        bool associationConfident,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken,
        ChapterRowGuard? rowGuard = null
    )
    {
        string notRoot = library.NotUpscaledLibraryPath;
        string oldRelative = chapter.RelativePath;
        string oldRelativeDirectory = Path.GetDirectoryName(oldRelative) ?? string.Empty;
        string oldPath = Path.Combine(notRoot, oldRelative);
        string canonicalDirectory = PathEscaper.EscapeDirectoryName(manga.PrimaryTitle);
        bool changed = false;

        string canonicalOriginalCandidatePath = Path.Combine(
            notRoot,
            ChapterArchivePath.Relative(manga.PrimaryTitle, chapter.FileName)
        );

        bool IsExcludedUpscaledSource(string path)
        {
            if (
                orphanUpscaledSourcePath is null
                || !ArchiveFileSafety.MayReferToSamePath(path, orphanUpscaledSourcePath)
            )
            {
                return false;
            }

            // The chapter's own original file is never an "orphan upscale", even when its metadata
            // or path makes it look upscaled: treating it as an upscale source would move or delete
            // the only original copy.
            if (ArchiveFileSafety.MayReferToSamePath(path, oldPath))
            {
                return false;
            }

            try
            {
                if (
                    File.Exists(chapter.NotUpscaledFullPath)
                    && ArchiveFileSafety.MayReferToSamePath(path, chapter.NotUpscaledFullPath)
                )
                {
                    return false;
                }
            }
            catch
            {
                // Navigation properties may not be populated; oldPath already covers the row path.
            }

            if (
                File.Exists(canonicalOriginalCandidatePath)
                && ArchiveFileSafety.MayReferToSamePath(path, canonicalOriginalCandidatePath)
            )
            {
                return false;
            }

            return true;
        }

        // Conservatively treat whatever exists at the chapter's original row path as the original,
        // regardless of whether it was detected as an upscaled file elsewhere.
        bool oldExists = File.Exists(oldPath);
        if (oldExists && ArchiveFileSafety.IsUnresolvableLinkEntry(oldPath))
        {
            // Some runtimes report a dangling/looping symlink as existing through File.Exists
            // even though its physical path cannot be resolved: never treat it as missing or as a
            // readable archive, and never move or delete the link entry.
            logger.LogWarning(
                "Original chapter path '{OldPath}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' is an unresolvable symlink entry (dangling or looping); treating the chapter as unverified and preserving the row, its files and any upscaled archive.",
                oldPath,
                chapter.FileName,
                chapter.Id,
                manga.PrimaryTitle
            );
            return (OriginalFileOutcome.Unverified, changed);
        }

        string? orphanOriginalPath = orphanOriginalRelativePath is not null
            ? Path.Combine(notRoot, orphanOriginalRelativePath)
            : null;
        bool orphanOriginalExists =
            orphanOriginalPath is not null
            && File.Exists(orphanOriginalPath)
            && !IsExcludedUpscaledSource(orphanOriginalPath);

        string finalRelative = oldRelative;
        string? locatedSourceRelative = null;

        if (oldExists)
        {
            if (
                orphanOriginalExists
                && !ArchiveFileSafety.MayReferToSamePath(orphanOriginalPath!, oldPath)
            )
            {
                bool identical = LibraryIntegrityFileOperations.FilesAreByteIdentical(
                    oldPath,
                    orphanOriginalPath!
                );
                bool canDeleteOrphan =
                    associationConfident
                    && uniqueFileNameMatch
                    && identical
                    && !ArchiveFileSafety.MayReferToSamePath(orphanOriginalPath!, oldPath);

                if (canDeleteOrphan)
                {
                    if (
                        await TryDeleteDuplicateFileGuardedAsync(
                            orphanOriginalPath!,
                            oldPath,
                            context,
                            library,
                            scanCache,
                            chapter.Id,
                            sourceTargetsOwnOriginal: true,
                            preservedTargetTargetsOwnOriginal: true,
                            "orphan duplicate original removal",
                            cancellationToken
                        )
                    )
                    {
                        logger.LogInformation(
                            "Deleted orphaned duplicate original file '{FileName}' at '{SourcePath}' (identical to the existing chapter archive).",
                            groupFileName ?? chapter.FileName,
                            orphanOriginalRelativePath
                        );
                        changed = true;
                    }
                    else
                    {
                        logger.LogWarning(
                            "Could not delete orphaned duplicate original file '{SourcePath}'. Leaving it in place.",
                            orphanOriginalPath
                        );
                    }
                }
                else
                {
                    logger.LogWarning(
                        "Preserving orphaned original file '{SourcePath}' because it differs from (or could not be verified identical to) the existing original for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}'.",
                        orphanOriginalRelativePath,
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle
                    );
                }
            }

            string targetRelative = string.Equals(
                oldRelativeDirectory,
                canonicalDirectory,
                StringComparison.Ordinal
            )
                ? oldRelative
                : ChapterArchivePath.Relative(manga.PrimaryTitle, chapter.FileName);
            string targetPath = Path.Combine(notRoot, targetRelative);

            if (!ArchiveFileSafety.MayReferToSamePath(oldPath, targetPath))
            {
                if (File.Exists(targetPath))
                {
                    bool identical = LibraryIntegrityFileOperations.FilesAreByteIdentical(
                        oldPath,
                        targetPath
                    );
                    if (identical)
                    {
                        if (
                            await TryDeleteDuplicateFileGuardedAsync(
                                oldPath,
                                targetPath,
                                context,
                                library,
                                scanCache,
                                chapter.Id,
                                sourceTargetsOwnOriginal: true,
                                preservedTargetTargetsOwnOriginal: true,
                                "duplicate original path cleanup",
                                cancellationToken
                            )
                        )
                        {
                            finalRelative = targetRelative;
                            changed = true;
                            logger.LogInformation(
                                "Replaced duplicate original chapter file at old path '{OldPath}' with canonical archive '{TargetPath}'.",
                                oldRelative,
                                targetRelative
                            );
                        }
                        else
                        {
                            logger.LogWarning(
                                "Could not delete duplicate original chapter file at old path '{OldPath}'. Preserving both files and keeping the chapter on '{OldPath}'.",
                                oldRelative,
                                oldRelative
                            );
                            finalRelative = oldRelative;
                        }
                    }
                    else
                    {
                        logger.LogWarning(
                            "Canonical original archive '{TargetPath}' already exists and differs from the chapter's archive at '{OldPath}'. Preserving both files.",
                            targetRelative,
                            oldRelative
                        );
                        finalRelative = oldRelative;
                    }
                }
                else if (
                    await TryMoveArchiveSameRootAsync(
                        oldPath,
                        targetPath,
                        notRoot,
                        context,
                        library,
                        scanCache,
                        chapter.Id,
                        sourceTargetsOwnOriginal: true,
                        targetTargetsOwnOriginal: true,
                        sourceUsesOwnOrDistinctCandidateGuard: false,
                        "original chapter relocation",
                        cancellationToken
                    )
                )
                {
                    finalRelative = targetRelative;
                    changed = true;
                    logger.LogInformation(
                        "Relocated original chapter file '{FileName}' from '{OldRelativePath}' to '{TargetRelativePath}'.",
                        chapter.FileName,
                        oldRelative,
                        targetRelative
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Failed to relocate original chapter file '{OldPath}' to canonical path '{TargetPath}'. Leaving it in place.",
                        oldPath,
                        targetPath
                    );
                    finalRelative = oldRelative;
                }
            }
        }
        else
        {
            var candidatePaths = new List<string>();
            var unresolvedCandidates = new List<string>();
            void AddCandidate(string path)
            {
                if (string.IsNullOrEmpty(path))
                {
                    return;
                }

                if (!File.Exists(path))
                {
                    if (
                        ArchiveFileSafety.IsUnresolvableLinkEntry(path)
                        && !unresolvedCandidates.Any(existing =>
                            ArchiveFileSafety.MayReferToSamePath(existing, path)
                        )
                    )
                    {
                        // A same-named dangling/looping symlink or inaccessible entry is an
                        // existing candidate that cannot be resolved; never drop it as missing.
                        unresolvedCandidates.Add(path);
                    }

                    return;
                }

                if (
                    IsExcludedUpscaledSource(path)
                    || candidatePaths.Any(existing =>
                        ArchiveFileSafety.MayReferToSamePath(existing, path)
                    )
                )
                {
                    return;
                }

                candidatePaths.Add(path);
            }

            string relativeFileName = Path.GetFileName(oldRelative);
            // The row path itself is checked even though File.Exists is false for a dangling or
            // looping symlink: such an entry is unresolvable, never missing.
            AddCandidate(oldPath);
            AddCandidate(
                Path.Combine(
                    notRoot,
                    ChapterArchivePath.Relative(manga.PrimaryTitle, chapter.FileName)
                )
            );
            foreach (string title in mangaTitles)
            {
                AddCandidate(
                    Path.Combine(notRoot, ChapterArchivePath.Relative(title, chapter.FileName))
                );
                if (
                    !string.IsNullOrEmpty(relativeFileName)
                    && !string.Equals(relativeFileName, chapter.FileName, StringComparison.Ordinal)
                )
                {
                    AddCandidate(
                        Path.Combine(notRoot, ChapterArchivePath.Relative(title, relativeFileName))
                    );
                }
            }

            if (orphanOriginalExists)
            {
                AddCandidate(orphanOriginalPath!);
            }

            bool recursiveSearchCompleted = false;
            if (string.IsNullOrWhiteSpace(notRoot) || !Directory.Exists(notRoot))
            {
                logger.LogWarning(
                    "Could not search for original chapter file '{FileName}' ({ChapterId}) under the not-upscaled library root '{Root}' because it is missing or inaccessible; treating the chapter as unverified.",
                    chapter.FileName,
                    chapter.Id,
                    notRoot
                );
            }
            else
            {
                RootFilenameCandidateSnapshot searchSnapshot;
                if (scanCache is not null)
                {
                    searchSnapshot = scanCache.SearchRootByFileName(notRoot, chapter.FileName);
                }
                else
                {
                    // No scan cache was passed; use a local cache that is disposed with this
                    // reconciliation instead of leaking an undisposed one.
                    await using LibraryScanCache localScanCache = new();
                    searchSnapshot = localScanCache.SearchRootByFileName(notRoot, chapter.FileName);
                }

                if (!searchSnapshot.Complete)
                {
                    logger.LogWarning(
                        searchSnapshot.Error,
                        "Could not complete recursive search for chapter '{FileName}' ({ChapterId}) under {Root}; treating the chapter as unverified.",
                        chapter.FileName,
                        chapter.Id,
                        notRoot
                    );
                }
                else
                {
                    recursiveSearchCompleted = true;
                }

                foreach (string entry in searchSnapshot.Paths)
                {
                    AddCandidate(entry);
                }
            }

            CandidateOwnershipContext ownership = await LoadCandidateOwnershipContextAsync(
                context,
                library,
                manga,
                mangaTitles,
                cancellationToken,
                scanCache
            );

            while (true)
            {
                var verifiedCandidates = new List<string>();
                foreach (string candidate in candidatePaths)
                {
                    string candidateRelative = Path.GetRelativePath(notRoot, candidate);
                    (ownership, CandidateOwnershipResult ownershipResult) =
                        await EvaluateCandidateOwnershipWithFreshIndexAsync(
                            context,
                            library,
                            manga,
                            mangaTitles,
                            ownership,
                            candidate,
                            candidateRelative,
                            chapter.Id,
                            cancellationToken,
                            scanCache
                        );
                    if (ownershipResult.Rejection == CandidateOwnershipRejection.IndexUnverifiable)
                    {
                        logger.LogWarning(
                            "Could not verify candidate ownership of original candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because the original archive index is stale or incomplete ({Reason}). Treating the chapter as unverified and preserving the row, all original candidates and any upscaled archive.",
                            candidateRelative,
                            chapter.FileName,
                            chapter.Id,
                            manga.PrimaryTitle,
                            ownershipResult.UnverifiableReason ?? ownership.UnverifiableReason
                        );
                        return (OriginalFileOutcome.Unverified, changed);
                    }

                    if (ownershipResult.IsOwned)
                    {
                        verifiedCandidates.Add(candidate);
                        continue;
                    }

                    if (
                        ownershipResult.Rejection
                        == CandidateOwnershipRejection.OtherChapterOriginal
                    )
                    {
                        logger.LogWarning(
                            "Ignoring same-named original candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because it is another chapter's original archive path.",
                            candidateRelative,
                            chapter.FileName,
                            chapter.Id,
                            manga.PrimaryTitle
                        );
                    }
                    else if (
                        ownershipResult.Rejection
                        == CandidateOwnershipRejection.ConflictingOwnership
                    )
                    {
                        logger.LogWarning(
                            "Ignoring same-named original candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because its ownership conflicts with another series (directory: '{Directory}', metadata series: '{MetadataSeries}').",
                            candidateRelative,
                            chapter.FileName,
                            chapter.Id,
                            manga.PrimaryTitle,
                            ownershipResult.CandidateDirectory,
                            ownershipResult.MetadataSeries
                        );
                    }
                    else
                    {
                        logger.LogDebug(
                            "Ignoring same-named original candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because its directory and metadata are not owned by this manga.",
                            candidateRelative,
                            chapter.FileName,
                            chapter.Id,
                            manga.PrimaryTitle
                        );
                    }
                }

                if (verifiedCandidates.Count > 1)
                {
                    logger.LogWarning(
                        "Found multiple possible original files for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}': {Candidates}. Leaving the chapter and all files untouched.",
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle,
                        string.Join(", ", verifiedCandidates)
                    );
                    return (OriginalFileOutcome.Ambiguous, changed);
                }

                if (ownership.IsUnverifiable && verifiedCandidates.Count == 0)
                {
                    logger.LogWarning(
                        "Could not verify original archive candidate ownership for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because the original archive index is stale or incomplete ({Reason}). Treating the chapter as unverified and preserving the row, its files and any upscaled archive.",
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle,
                        ownership.UnverifiableReason
                    );
                    return (OriginalFileOutcome.Unverified, changed);
                }

                // An incomplete or failed search can never prove the original is absent, and a
                // candidate found from a partial listing must not be adopted or relocated on that
                // basis: treat the chapter as unverified so the row and its upscaled archive survive.
                if (verifiedCandidates.Count <= 1 && !recursiveSearchCompleted)
                {
                    logger.LogWarning(
                        "The search for original chapter file '{FileName}' ({ChapterId}) of series '{SeriesTitle}' under '{Root}' could not be completed; treating the chapter as unverified and leaving the chapter and all files untouched.",
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle,
                        notRoot
                    );
                    return (OriginalFileOutcome.Unverified, changed);
                }

                if (unresolvedCandidates.Count > 0)
                {
                    logger.LogWarning(
                        "Found same-named original chapter entry/entries for '{FileName}' ({ChapterId}) of series '{SeriesTitle}' that could not be resolved as a regular file (dangling/looping symlink or inaccessible entry): {Candidates}. Treating the chapter as unverified and leaving the chapter and all files untouched.",
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle,
                        string.Join(", ", unresolvedCandidates)
                    );
                    return (OriginalFileOutcome.Unverified, changed);
                }

                if (verifiedCandidates.Count == 0)
                {
                    if (candidatePaths.Count == 0)
                    {
                        // A verified-zero candidate outcome is only a deferred hint: the
                        // missing-chapter commit protocol re-validates against fresh all-root maps
                        // and the fresh epoch original index before removing any row.
                        var expectedOriginalPaths = new List<string>
                        {
                            oldPath,
                            canonicalOriginalCandidatePath,
                        };
                        foreach (string title in mangaTitles)
                        {
                            expectedOriginalPaths.Add(
                                Path.Combine(
                                    notRoot,
                                    ChapterArchivePath.Relative(title, chapter.FileName)
                                )
                            );
                            if (
                                !string.IsNullOrEmpty(relativeFileName)
                                && !string.Equals(
                                    relativeFileName,
                                    chapter.FileName,
                                    StringComparison.Ordinal
                                )
                            )
                            {
                                expectedOriginalPaths.Add(
                                    Path.Combine(
                                        notRoot,
                                        ChapterArchivePath.Relative(title, relativeFileName)
                                    )
                                );
                            }
                        }

                        foreach (string expectedOriginalPath in expectedOriginalPaths)
                        {
                            if (
                                !File.Exists(expectedOriginalPath)
                                && ArchiveFileSafety.IsUnresolvableLinkEntry(expectedOriginalPath)
                            )
                            {
                                logger.LogWarning(
                                    "Expected original chapter path '{ExpectedPath}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' exists only as an unresolvable directory entry (dangling/looping symlink or inaccessible entry); treating the chapter as unverified and preserving the row and files.",
                                    expectedOriginalPath,
                                    chapter.FileName,
                                    chapter.Id,
                                    manga.PrimaryTitle
                                );
                                return (OriginalFileOutcome.Unverified, changed);
                            }
                        }

                        return (OriginalFileOutcome.Missing, changed);
                    }

                    logger.LogWarning(
                        "Found same-named original candidate file(s) for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}', but none could be verified as owned by this series. Leaving the chapter and all candidate files untouched.",
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle
                    );
                    return (OriginalFileOutcome.Unverified, changed);
                }

                candidatePaths = verifiedCandidates;
                break;
            }

            string sourcePath = candidatePaths[0];
            string sourceRelative = Path.GetRelativePath(notRoot, sourcePath);
            locatedSourceRelative = sourceRelative;
            string sourceDirectory = Path.GetDirectoryName(sourceRelative) ?? string.Empty;
            string targetRelative = string.Equals(
                sourceDirectory,
                canonicalDirectory,
                StringComparison.Ordinal
            )
                ? sourceRelative
                : ChapterArchivePath.Relative(manga.PrimaryTitle, chapter.FileName);
            string targetPath = Path.Combine(notRoot, targetRelative);

            if (!ArchiveFileSafety.MayReferToSamePath(sourcePath, targetPath))
            {
                if (File.Exists(targetPath))
                {
                    bool identical = LibraryIntegrityFileOperations.FilesAreByteIdentical(
                        sourcePath,
                        targetPath
                    );
                    if (identical)
                    {
                        if (
                            await TryDeleteDuplicateFileGuardedAsync(
                                sourcePath,
                                targetPath,
                                context,
                                library,
                                scanCache,
                                chapter.Id,
                                sourceTargetsOwnOriginal: true,
                                preservedTargetTargetsOwnOriginal: true,
                                "duplicate original path cleanup",
                                cancellationToken
                            )
                        )
                        {
                            finalRelative = targetRelative;
                            changed = true;
                            logger.LogInformation(
                                "Deleted duplicate original file '{SourcePath}' while canonical archive '{TargetPath}' exists.",
                                sourceRelative,
                                targetRelative
                            );
                        }
                        else
                        {
                            logger.LogWarning(
                                "Could not delete duplicate original file '{SourcePath}' while canonical archive '{TargetPath}' exists. Preserving both files and keeping the chapter on the verified source '{SourcePath}'.",
                                sourceRelative,
                                targetRelative,
                                sourceRelative
                            );
                            finalRelative = sourceRelative;
                            if (
                                !string.Equals(
                                    chapter.RelativePath,
                                    sourceRelative,
                                    StringComparison.Ordinal
                                )
                            )
                            {
                                changed = true;
                            }
                        }
                    }
                    else
                    {
                        logger.LogWarning(
                            "Found original archive '{SourcePath}' and a differing canonical archive '{TargetPath}' for chapter '{FileName}' ({ChapterId}). Preserving both files and keeping the row on the verified source.",
                            sourceRelative,
                            targetRelative,
                            chapter.FileName,
                            chapter.Id
                        );
                        finalRelative = sourceRelative;
                        if (
                            !string.Equals(
                                chapter.RelativePath,
                                sourceRelative,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            changed = true;
                        }
                    }
                }
                else if (
                    await TryMoveArchiveSameRootAsync(
                        sourcePath,
                        targetPath,
                        notRoot,
                        context,
                        library,
                        scanCache,
                        chapter.Id,
                        sourceTargetsOwnOriginal: true,
                        targetTargetsOwnOriginal: true,
                        sourceUsesOwnOrDistinctCandidateGuard: true,
                        "original chapter relocation",
                        cancellationToken
                    )
                )
                {
                    finalRelative = targetRelative;
                    changed = true;
                    logger.LogInformation(
                        "Located original chapter file '{FileName}' at '{SourcePath}' and relocated it to '{TargetRelativePath}'.",
                        chapter.FileName,
                        sourceRelative,
                        targetRelative
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Failed to move original chapter file from '{SourcePath}' to '{TargetPath}'. Leaving it untouched.",
                        sourcePath,
                        targetPath
                    );
                    finalRelative = oldRelative;
                }
            }
            else
            {
                finalRelative = targetRelative;
                if (!string.Equals(chapter.RelativePath, targetRelative, StringComparison.Ordinal))
                {
                    changed = true;
                    logger.LogInformation(
                        "Updated chapter '{FileName}' ({ChapterId}) path to located archive '{RelativePath}'.",
                        chapter.FileName,
                        chapter.Id,
                        targetRelative
                    );
                }
            }
        }

        if (!string.Equals(chapter.RelativePath, finalRelative, StringComparison.Ordinal))
        {
            (
                OriginalArchiveIndex? rowIndex,
                LibraryScanCache.LibraryMutationCommitEpoch? rowEpoch
            ) = await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
            if (rowIndex is null || rowEpoch is null)
            {
                logger.LogWarning(
                    "Preserving chapter {chapterFileName} ({chapterId}) on its current path because a fresh complete original archive index under the library mutation gate is unavailable for the row path update.",
                    chapter.FileName,
                    chapter.Id
                );
                return (OriginalFileOutcome.Ok, changed);
            }

            ActivateMutationBatchContext(rowEpoch);
            try
            {
                string oldRowRelative = chapter.RelativePath;
                chapter.RelativePath = finalRelative;
                UpdateActiveEpochRowPathForChapter(
                    library,
                    scanCache,
                    chapter.Id,
                    chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0,
                    chapter.RelativePath,
                    chapter.FileName
                );
                changed = true;
                var priorUpscaledRelatives = new List<string>();
                if (
                    !string.IsNullOrEmpty(locatedSourceRelative)
                    && !string.Equals(
                        locatedSourceRelative,
                        finalRelative,
                        StringComparison.Ordinal
                    )
                )
                {
                    priorUpscaledRelatives.Add(locatedSourceRelative);
                }

                if (
                    !string.Equals(oldRowRelative, finalRelative, StringComparison.Ordinal)
                    && !priorUpscaledRelatives.Contains(oldRowRelative, StringComparer.Ordinal)
                )
                {
                    priorUpscaledRelatives.Add(oldRowRelative);
                }

                foreach (string priorRelative in priorUpscaledRelatives)
                {
                    await RelocateUpscaledAfterOriginalPathChangeAsync(
                        context,
                        library,
                        scanCache,
                        chapter.Id,
                        priorRelative,
                        finalRelative,
                        cancellationToken
                    );
                }

                int updatedChapterId = chapter.Id;
                int updatedMangaId =
                    chapter.MangaId != 0 ? chapter.MangaId
                    : manga.Id != 0 ? manga.Id
                    : chapter.Manga?.Id ?? 0;
                rowEpoch.Batch.MarkMutationStarting();
                try
                {
                    await PersistChapterMutationsAsync(
                        context,
                        chapter,
                        rowGuard,
                        cancellationToken
                    );
                }
                catch
                {
                    InvalidateSharedOriginalIndex(library, scanCache);
                    rowEpoch.Poison();
                    throw;
                }

                await PublishChapterOriginalIndexUpdateAsync(
                    context,
                    library,
                    scanCache,
                    updatedChapterId,
                    updatedMangaId,
                    chapter.RelativePath,
                    chapter.FileName,
                    cancellationToken
                );
            }
            finally
            {
                await DisposeTransientEpochAsync(rowEpoch);
            }
        }

        return (OriginalFileOutcome.Ok, changed);
    }

    private async Task RelocateUpscaledAfterOriginalPathChangeAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int ownerChapterId,
        string oldRelative,
        string newRelative,
        CancellationToken cancellationToken
    )
    {
        if (
            string.IsNullOrEmpty(library.UpscaledLibraryPath)
            || string.Equals(oldRelative, newRelative, StringComparison.Ordinal)
        )
        {
            return;
        }

        try
        {
            string upscaledRoot = library.UpscaledLibraryPath;
            string oldUpscaledPath = Path.Combine(upscaledRoot, oldRelative);
            string newUpscaledPath = Path.Combine(upscaledRoot, newRelative);
            if (ArchiveFileSafety.MayReferToSamePath(oldUpscaledPath, newUpscaledPath))
            {
                return;
            }

            if (!File.Exists(oldUpscaledPath))
            {
                return;
            }

            if (!File.Exists(newUpscaledPath))
            {
                if (
                    await MoveUpscaledFileIntoLibraryAsync(
                        context,
                        library,
                        scanCache,
                        ownerChapterId,
                        oldUpscaledPath,
                        newRelative,
                        newUpscaledPath,
                        cancellationToken
                    )
                )
                {
                    logger.LogInformation(
                        "Relocated upscaled archive from '{OldPath}' to '{NewPath}' after original path change.",
                        oldRelative,
                        newRelative
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Failed to relocate upscaled archive from '{OldPath}' to '{NewPath}'.",
                        oldRelative,
                        newRelative
                    );
                }
            }
            else if (
                LibraryIntegrityFileOperations.FilesAreByteIdentical(
                    oldUpscaledPath,
                    newUpscaledPath
                )
            )
            {
                if (
                    !await TryDeleteDuplicateFileGuardedAsync(
                        oldUpscaledPath,
                        newUpscaledPath,
                        context,
                        library,
                        scanCache,
                        ownerChapterId,
                        sourceTargetsOwnOriginal: false,
                        preservedTargetTargetsOwnOriginal: false,
                        "duplicate upscaled archive cleanup",
                        cancellationToken
                    )
                )
                {
                    logger.LogWarning(
                        "Could not delete duplicate upscaled archive '{OldPath}' while canonical archive '{NewPath}' exists. Preserving both files.",
                        oldRelative,
                        newRelative
                    );
                }
            }
            else
            {
                logger.LogWarning(
                    "Both upscaled archive '{OldPath}' and canonical archive '{NewPath}' exist and differ; preserving both files.",
                    oldRelative,
                    newRelative
                );
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to relocate upscaled archive from '{OldRelative}' to '{NewRelative}'.",
                oldRelative,
                newRelative
            );
        }
    }

    private async Task<IntegrityCheckResult> CheckSplitIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        var splitState = await context
            .ChapterSplitProcessingStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapter.Id, cancellationToken);

        if (splitState == null)
        {
            // No split processing state - nothing to check
            return IntegrityCheckResult.Ok;
        }

        var findings = await context
            .StripSplitFindings.AsNoTracking()
            .Where(f => f.ChapterId == chapter.Id)
            .ToListAsync(cancellationToken);

        // A chapter left at Processing with no live apply/detection task is stale: the task was
        // canceled or removed (or the process died between enqueue and processing), and neither the
        // cancel path nor RemoveTaskAsync resets the split state. Reset it so the pill does not spin
        // forever and the apply can be re-run.
        if (splitState.Status == SplitProcessingStatus.Processing)
        {
            bool hasLiveTask =
                await splitProcessingCoordinator.HasExistingApplyTaskAsync(
                    chapter.Id,
                    context,
                    cancellationToken
                ) || await HasExistingDetectionTaskAsync(context, chapter.Id, cancellationToken);
            if (!hasLiveTask)
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) is stuck at split status 'Processing' with no live apply/detection task. Resetting so the split application can be re-run.",
                    chapter.FileName,
                    chapter.Id
                );

                if (findings.Count > 0)
                {
                    await stateManager.SetDetectedAsync(
                        chapter.Id,
                        splitState.LastProcessedDetectorVersion,
                        context,
                        cancellationToken
                    );
                }
                else
                {
                    await stateManager.DeleteStateAsync(chapter.Id, context, cancellationToken);
                }

                return IntegrityCheckResult.Corrected;
            }
        }

        if (splitState.Status == SplitProcessingStatus.NoSplitsFound)
        {
            if (findings.Any())
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) has split status 'NoSplitsFound' but findings exist. Resetting status to Detected.",
                    chapter.FileName,
                    chapter.Id
                );

                await stateManager.SetDetectedAsync(
                    chapter.Id,
                    splitState.LastProcessedDetectorVersion,
                    context,
                    cancellationToken
                );

                return IntegrityCheckResult.Corrected;
            }

            if (
                splitState.LastProcessedDetectorVersion
                < SplitDetectionService.CURRENT_DETECTOR_VERSION
            )
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) has split status 'NoSplitsFound' but detection is missing or outdated. Resetting state to ensure re-detection.",
                    chapter.FileName,
                    chapter.Id
                );

                // Removing the state (instead of just changing the status) forces the next integrity
                // check to go through the normal detection pipeline with a clean slate. This avoids
                // having to emulate intermediate status transitions for older detector versions and
                // keeps all version-upgrade semantics centralized in the detection logic itself.
                await stateManager.DeleteStateAsync(chapter.Id, context, cancellationToken);

                return IntegrityCheckResult.Corrected;
            }
        }

        if (splitState.Status == SplitProcessingStatus.Detected && findings.Count == 0)
        {
            logger.LogInformation(
                "Chapter {chapterFileName} ({chapterId}) has split status 'Detected' but 0 findings. Updating status to 'NoSplitsFound'.",
                chapter.FileName,
                chapter.Id
            );

            await stateManager.SetNoSplitsFoundAsync(
                chapter.Id,
                SplitDetectionService.CURRENT_DETECTOR_VERSION,
                context,
                cancellationToken
            );
            return IntegrityCheckResult.Corrected;
        }

        // Check 1: Status is "Applied" but no findings exist
        // However, if LastProcessedDetectorVersion > 0, it means detection was run and found no splits,
        // so this is a valid state (e.g., for large digital banners that can't be split)
        if (
            splitState.Status == SplitProcessingStatus.Applied
            && findings.Count == 0
            && splitState.LastProcessedDetectorVersion == 0
        )
        {
            logger.LogWarning(
                "Chapter {chapterFileName} ({chapterId}) has split status 'Applied' but no split findings exist and detection was never run. Resetting status to Detected.",
                chapter.FileName,
                chapter.Id
            );

            await stateManager.SetDetectedAsync(chapter.Id, 0, context, cancellationToken);

            return IntegrityCheckResult.Corrected;
        }

        // Check 2: Findings exist but status indicates they were never detected
        if (
            findings.Count > 0
            && splitState.LastProcessedDetectorVersion == 0
            && splitState.Status != SplitProcessingStatus.Detected
        )
        {
            logger.LogWarning(
                "Chapter {chapterFileName} ({chapterId}) has {count} split findings but LastProcessedDetectorVersion is 0. Correcting.",
                chapter.FileName,
                chapter.Id,
                findings.Count
            );

            await stateManager.SetDetectedAsync(
                chapter.Id,
                findings.Max(f => f.DetectorVersion),
                context,
                cancellationToken
            );

            return IntegrityCheckResult.Corrected;
        }

        // Check 3: Findings exist with splits but status is "Applied" - verify splits were actually applied
        if (
            splitState.Status == SplitProcessingStatus.Applied
            && findings.Any()
            && File.Exists(chapter.NotUpscaledFullPath)
        )
        {
            try
            {
                using var archive = System.IO.Compression.ZipFile.OpenRead(
                    chapter.NotUpscaledFullPath
                );
                var imageFiles = archive
                    .Entries.Where(e =>
                        Shared.Constants.ImageConstants.SupportedImageExtensions.Contains(
                            Path.GetExtension(e.Name).ToLower()
                        )
                    )
                    .Select(e => Path.GetFileNameWithoutExtension(e.Name))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                // Check if any split parts exist in the archive
                bool hasSplitParts = false;
                foreach (var finding in findings)
                {
                    // Look for _part1, _part2, etc. suffixes
                    if (
                        imageFiles.Any(f =>
                            f.StartsWith(
                                finding.PageFileName + "_part",
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                    )
                    {
                        hasSplitParts = true;
                        break;
                    }
                }

                // Check if original unsplit pages still exist
                bool hasOriginalPages = findings.Any(finding =>
                    imageFiles.Contains(finding.PageFileName)
                );

                if (!hasSplitParts && hasOriginalPages)
                {
                    logger.LogWarning(
                        "Chapter {chapterFileName} ({chapterId}) has split status 'Applied' but split parts are not found in archive. Re-enqueueing split application.",
                        chapter.FileName,
                        chapter.Id
                    );

                    await stateManager.SetDetectedAsync(
                        chapter.Id,
                        splitState.LastProcessedDetectorVersion,
                        context,
                        cancellationToken
                    );

                    // Re-enqueue split application
                    await taskQueue.EnqueueAsync(
                        new ApplySplitsTask(chapter, splitState.LastProcessedDetectorVersion)
                    );

                    return IntegrityCheckResult.Corrected;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to verify split application for chapter {chapterFileName} ({chapterId}). Skipping split integrity check.",
                    chapter.FileName,
                    chapter.Id
                );
            }
        }

        return IntegrityCheckResult.Ok;
    }

    private async Task<IntegrityCheckResult> CheckUpscaledIntegrity(
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null,
        ArchiveInspection? originalInspection = null
    )
    {
        return await CheckUpscaledIntegrity(
            dbContext,
            chapter,
            cancellationToken,
            scanCache,
            originalInspection
        );
    }

    private async Task<IntegrityCheckResult> CheckUpscaledIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null,
        ArchiveInspection? originalInspection = null,
        ChapterRowGuard? rowGuard = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        Library? library = chapter.Manga?.Library;
        string? upscaledRoot = string.IsNullOrEmpty(library?.UpscaledLibraryPath)
            ? null
            : library.UpscaledLibraryPath;
        IReadOnlyCollection<string> mangaTitles =
            library != null
                ? await GetOwnedSeriesTitlesAsync(
                    context,
                    chapter.Manga!,
                    logger,
                    ct,
                    scanCache,
                    library: library
                )
                : [chapter.Manga?.PrimaryTitle ?? string.Empty];
        string canonicalRelative =
            library != null
                ? LibraryIntegrityFileOperations.ComputeCanonicalRelativePath(
                    chapter.Manga!,
                    chapter
                )
                : chapter.RelativePath;
        string? canonicalPath =
            upscaledRoot != null ? Path.Combine(upscaledRoot, canonicalRelative) : null;
        bool canonicalExists = canonicalPath != null && File.Exists(canonicalPath);

        if (!chapter.IsUpscaled)
        {
            if (!canonicalExists)
            {
                if (upscaledRoot != null)
                {
                    AlternateUpscaleOutcome alternateOutcome =
                        await TryRelocateAlternateUpscaledAsync(
                            context,
                            chapter,
                            canonicalRelative,
                            canonicalPath!,
                            mangaTitles,
                            scanCache,
                            ct,
                            rowGuard
                        );
                    if (alternateOutcome == AlternateUpscaleOutcome.Relocated)
                    {
                        return IntegrityCheckResult.Corrected;
                    }

                    if (
                        alternateOutcome == AlternateUpscaleOutcome.MoveFailed
                        || alternateOutcome == AlternateUpscaleOutcome.MetadataFailed
                    )
                    {
                        await TryScheduleIntegrityRecoveryAsync(
                            context,
                            chapter.Manga?.Library,
                            ct
                        );
                        return IntegrityCheckResult.Invalid;
                    }
                }

                return IntegrityCheckResult.Ok;
            }

            bool hasExistingUpscaleTask = await HasExistingUpscaleTaskAsync(
                context,
                chapter.Id,
                ct
            );

            // Do not modify the chapter from under the processing task unless the canonical
            // upscale already has the expected page set (the task already produced it).
            if (hasExistingUpscaleTask)
            {
                bool pagesEqual = await PagesEqualSafeAsync(
                    chapter.NotUpscaledFullPath,
                    canonicalPath
                );
                if (!pagesEqual)
                {
                    return IntegrityCheckResult.MaybeInProgress;
                }
            }

            await EnsureChapterPathMatchesCanonicalAsync(
                context,
                library!,
                chapter,
                canonicalRelative,
                scanCache,
                ct,
                rowGuard
            );

            return await CheckUpscaledArchiveValidity(
                context,
                chapter,
                ct,
                scanCache,
                originalInspection,
                rowGuard
            );
        }
        else
        {
            if (canonicalExists)
            {
                await EnsureChapterPathMatchesCanonicalAsync(
                    context,
                    library!,
                    chapter,
                    canonicalRelative,
                    scanCache,
                    ct,
                    rowGuard
                );
                return await CheckUpscaledArchiveValidity(
                    context,
                    chapter,
                    ct,
                    scanCache,
                    originalInspection,
                    rowGuard
                );
            }

            if (upscaledRoot != null)
            {
                AlternateUpscaleOutcome alternateOutcome = await TryRelocateAlternateUpscaledAsync(
                    context,
                    chapter,
                    canonicalRelative,
                    canonicalPath!,
                    mangaTitles,
                    scanCache,
                    ct,
                    rowGuard
                );
                if (alternateOutcome == AlternateUpscaleOutcome.Relocated)
                {
                    return IntegrityCheckResult.Corrected;
                }

                if (alternateOutcome == AlternateUpscaleOutcome.Unverified)
                {
                    return IntegrityCheckResult.Ok;
                }

                if (alternateOutcome == AlternateUpscaleOutcome.Ambiguous)
                {
                    // More than one plausible archive: keep the entity intact and let a human decide.
                    return IntegrityCheckResult.Invalid;
                }

                if (
                    alternateOutcome == AlternateUpscaleOutcome.MoveFailed
                    || alternateOutcome == AlternateUpscaleOutcome.MetadataFailed
                )
                {
                    // The alternate archive could not be relocated/updated safely: keep the row,
                    // its IsUpscaled flag and every archive intact and schedule integrity recovery
                    // rather than pretending the upscale is missing.
                    await TryScheduleIntegrityRecoveryAsync(context, chapter.Manga?.Library, ct);
                    return IntegrityCheckResult.Invalid;
                }
            }

            logger.LogWarning(
                "Upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing. Marking as not upscaled.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga?.PrimaryTitle
            );
            chapter.IsUpscaled = false;
            await PersistChapterMutationsAsync(context, chapter, rowGuard, ct);
            // The chapter is genuinely not upscaled anymore: its per-page rows must not survive.
            await TryClearChapterUpscaleRowsAsync(chapter.Id, ct);
            return IntegrityCheckResult.Missing;
        }
    }

    private enum AlternateUpscaleOutcome
    {
        None,
        Relocated,
        Ambiguous,
        Unverified,
        MoveFailed,
        MetadataFailed,
    }

    internal async Task EnsureChapterPathMatchesCanonicalAsync(
        ApplicationDbContext context,
        Library library,
        Chapter chapter,
        string canonicalRelative,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken,
        ChapterRowGuard? rowGuard = null
    )
    {
        if (
            string.Equals(chapter.RelativePath, canonicalRelative, StringComparison.Ordinal)
            || string.IsNullOrEmpty(library.NotUpscaledLibraryPath)
        )
        {
            return;
        }

        string oldRelative = chapter.RelativePath;
        string canonicalOriginal = Path.Combine(library.NotUpscaledLibraryPath, canonicalRelative);
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        bool oldExists = File.Exists(oldOriginal);
        bool canonicalExists = File.Exists(canonicalOriginal);
        if (oldExists)
        {
            if (!canonicalExists)
            {
                // Original still lives only at the old path.
                return;
            }

            if (
                !LibraryIntegrityFileOperations.FilesAreByteIdentical(
                    oldOriginal,
                    canonicalOriginal
                )
            )
            {
                // Both originals exist and differ: keep the row on the verified old source.
                return;
            }
        }
        else if (!canonicalExists)
        {
            // Neither path has an original; do not rebind to an unoccupied canonical path.
            return;
        }

        if (
            !await EnsureRootAllowsMutationAsync(
                library,
                "canonical original path rebind",
                scanCache,
                cancellationToken
            )
        )
        {
            return;
        }

        (
            OriginalArchiveIndex? rebindIndex,
            LibraryScanCache.LibraryMutationCommitEpoch? rebindEpoch
        ) = await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
        if (rebindIndex is null || rebindEpoch is null)
        {
            logger.LogWarning(
                "Preserving chapter {chapterFileName} ({chapterId}) on its current path because a fresh complete original archive index under the library mutation gate is unavailable for canonical original path rebind.",
                chapter.FileName,
                chapter.Id
            );
            return;
        }

        ActivateMutationBatchContext(rebindEpoch);
        try
        {
            bool rebindAllowed = EvaluateOriginalGuard(
                rebindIndex,
                canonicalOriginal,
                chapter.Id,
                operationTargetsOwnOriginal: true,
                "canonical original path rebind"
            );
            if (rebindAllowed)
            {
                string? movedConflict = rebindEpoch.FindMovedOriginalConflict(
                    canonicalOriginal,
                    rebindIndex,
                    chapter.Id,
                    operationTargetsOwnOriginal: true
                );
                if (movedConflict is not null)
                {
                    logger.LogWarning(
                        "Preserving archive during canonical original path rebind: {Reason}.",
                        movedConflict
                    );
                    rebindAllowed = false;
                }
            }

            if (!rebindAllowed)
            {
                return;
            }

            chapter.RelativePath = canonicalRelative;
            UpdateActiveEpochRowPathForChapter(
                library,
                scanCache,
                chapter.Id,
                chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0,
                chapter.RelativePath,
                chapter.FileName
            );
            await RelocateUpscaledAfterOriginalPathChangeAsync(
                context,
                library,
                scanCache,
                chapter.Id,
                oldRelative,
                canonicalRelative,
                cancellationToken
            );
            int reboundChapterId = chapter.Id;
            int reboundMangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
            rebindEpoch.Batch.MarkMutationStarting();
            try
            {
                await PersistChapterMutationsAsync(context, chapter, rowGuard, cancellationToken);
            }
            catch
            {
                InvalidateSharedOriginalIndex(library, scanCache);
                rebindEpoch.Poison();
                throw;
            }

            await PublishChapterOriginalIndexUpdateAsync(
                context,
                library,
                scanCache,
                reboundChapterId,
                reboundMangaId,
                chapter.RelativePath,
                chapter.FileName,
                cancellationToken
            );
        }
        finally
        {
            await DisposeTransientEpochAsync(rebindEpoch);
        }
    }

    private async Task<AlternateUpscaleOutcome> TryRelocateAlternateUpscaledAsync(
        ApplicationDbContext context,
        Chapter chapter,
        string canonicalRelative,
        string canonicalPath,
        IReadOnlyCollection<string> mangaTitles,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken,
        ChapterRowGuard? rowGuard = null
    )
    {
        string? upscaledRoot = chapter.Manga.Library.UpscaledLibraryPath;
        if (string.IsNullOrEmpty(upscaledRoot))
        {
            return AlternateUpscaleOutcome.None;
        }

        var candidatePaths = new List<string>();
        void AddCandidate(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
            {
                return;
            }

            string fullPath = Path.Combine(upscaledRoot, relativePath);
            if (
                ArchiveFileSafety.PathsAreExactlyEqual(fullPath, canonicalPath)
                || !File.Exists(fullPath)
                || candidatePaths.Any(existing =>
                    ArchiveFileSafety.MayReferToSamePath(existing, fullPath)
                )
            )
            {
                return;
            }

            candidatePaths.Add(fullPath);
        }

        string relativeFileName = Path.GetFileName(chapter.RelativePath);
        foreach (string title in mangaTitles)
        {
            AddCandidate(ChapterArchivePath.Relative(title, chapter.FileName));
            if (
                !string.IsNullOrEmpty(relativeFileName)
                && !string.Equals(relativeFileName, chapter.FileName, StringComparison.Ordinal)
            )
            {
                AddCandidate(ChapterArchivePath.Relative(title, relativeFileName));
            }
        }

        // The row path itself may already point at the upscaled archive, just under a stale
        // directory; include it as a candidate to repair a drifted path.
        AddCandidate(chapter.RelativePath);

        // Legacy/old-title directories may not be in PrimaryTitle/OtherTitles (for example after
        // a rename with addOldToAlternative:false). This recursive fallback is only for recovery
        // of a chapter that was already marked upscaled; every candidate (title-based, row-path
        // and recursive) is ownership-checked below before it can be adopted.
        if (chapter.IsUpscaled)
        {
            try
            {
                if (Directory.Exists(upscaledRoot))
                {
                    RootFilenameCandidateSnapshot snapshot;
                    if (scanCache is not null)
                    {
                        snapshot = scanCache.SearchRootByFileName(upscaledRoot, chapter.FileName);
                    }
                    else
                    {
                        // No scan cache was passed; use a local cache that is disposed with this
                        // relocation instead of leaking an undisposed one.
                        await using LibraryScanCache localScanCache = new();
                        snapshot = localScanCache.SearchRootByFileName(
                            upscaledRoot,
                            chapter.FileName
                        );
                    }

                    if (!snapshot.Complete)
                    {
                        scanCache?.InvalidateFilenameIndexesForPaths(upscaledRoot);
                        logger.LogWarning(
                            snapshot.Error,
                            "Could not complete recursive search for alternate upscale '{FileName}' under {Root}.",
                            chapter.FileName,
                            upscaledRoot
                        );
                    }

                    foreach (string file in snapshot.Paths)
                    {
                        AddCandidate(Path.GetRelativePath(upscaledRoot, file));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                scanCache?.InvalidateFilenameIndexesForPaths(upscaledRoot);
                throw;
            }
            catch (Exception ex)
            {
                scanCache?.InvalidateFilenameIndexesForPaths(upscaledRoot);
                logger.LogWarning(
                    ex,
                    "Could not complete recursive search for alternate upscale '{FileName}' under {Root}.",
                    chapter.FileName,
                    upscaledRoot
                );
            }
        }

        if (candidatePaths.Count > 0)
        {
            CandidateOwnershipContext ownership = await LoadCandidateOwnershipContextAsync(
                context,
                chapter.Manga.Library,
                chapter.Manga,
                mangaTitles,
                cancellationToken,
                scanCache
            );

            var filteredCandidates = new List<string>();
            foreach (string candidate in candidatePaths)
            {
                string candidateRelative = Path.GetRelativePath(upscaledRoot, candidate);
                (ownership, CandidateOwnershipResult ownershipResult) =
                    await EvaluateCandidateOwnershipWithFreshIndexAsync(
                        context,
                        chapter.Manga.Library,
                        chapter.Manga,
                        mangaTitles,
                        ownership,
                        candidate,
                        candidateRelative,
                        chapter.Id,
                        cancellationToken,
                        scanCache
                    );
                if (ownershipResult.Rejection == CandidateOwnershipRejection.IndexUnverifiable)
                {
                    logger.LogWarning(
                        "Could not verify candidate ownership of alternate upscale candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because the original archive index is stale or incomplete ({Reason}). Preserving the candidate, source, row and all files.",
                        candidate,
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle,
                        ownershipResult.UnverifiableReason ?? ownership.UnverifiableReason
                    );
                    return AlternateUpscaleOutcome.Unverified;
                }

                if (ownershipResult.IsOwned)
                {
                    filteredCandidates.Add(candidate);
                    continue;
                }

                if (ownershipResult.Rejection == CandidateOwnershipRejection.OtherChapterOriginal)
                {
                    logger.LogWarning(
                        "Ignoring alternate upscale candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) because it is an existing chapter's original archive path.",
                        candidate,
                        chapter.FileName,
                        chapter.Id
                    );
                }
                else if (
                    ownershipResult.Rejection == CandidateOwnershipRejection.ConflictingOwnership
                )
                {
                    logger.LogWarning(
                        "Ignoring alternate upscale candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) because its ownership conflicts with another series (directory: '{Directory}', metadata series: '{MetadataSeries}').",
                        candidate,
                        chapter.FileName,
                        chapter.Id,
                        ownershipResult.CandidateDirectory,
                        ownershipResult.MetadataSeries
                    );
                }
                else
                {
                    logger.LogDebug(
                        "Ignoring alternate upscale candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because its directory and metadata are not owned by this manga.",
                        candidate,
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                }
            }

            candidatePaths = filteredCandidates;
        }

        if (candidatePaths.Count == 0)
        {
            return AlternateUpscaleOutcome.None;
        }

        if (candidatePaths.Count > 1)
        {
            logger.LogWarning(
                "Found multiple possible upscaled archives for chapter {chapterFileName} ({chapterId}) of {seriesTitle}: {Candidates}. Leaving them untouched.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle,
                string.Join(", ", candidatePaths)
            );
            return AlternateUpscaleOutcome.Ambiguous;
        }

        string sourcePath = candidatePaths[0];
        string sourceRelative = Path.GetRelativePath(upscaledRoot, sourcePath);

        UpscalerProfileJsonDto? profileDto = null;
        try
        {
            var (_, detectedProfile) = await chapterProcessingService.DetectUpscaledFileAsync(
                sourcePath,
                sourceRelative,
                cancellationToken
            );
            profileDto = detectedProfile;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not detect upscaler profile for alternate upscale {SourcePath}.",
                sourcePath
            );
        }

        string notRoot = chapter.Manga.Library.NotUpscaledLibraryPath;
        string canonicalOriginal = Path.Combine(notRoot, canonicalRelative);
        string oldOriginal = Path.Combine(notRoot, chapter.RelativePath);
        bool rowAlreadyCanonical = string.Equals(
            chapter.RelativePath,
            canonicalRelative,
            StringComparison.Ordinal
        );
        bool oldOriginalExists = !rowAlreadyCanonical && File.Exists(oldOriginal);
        bool canonicalOriginalExists = File.Exists(canonicalOriginal);
        bool canAdoptAtCanonical = rowAlreadyCanonical
            ? canonicalOriginalExists
            : canonicalOriginalExists
                && (
                    !oldOriginalExists
                    || LibraryIntegrityFileOperations.FilesAreByteIdentical(
                        oldOriginal,
                        canonicalOriginal
                    )
                );
        if (!canAdoptAtCanonical)
        {
            logger.LogWarning(
                "Cannot adopt alternate upscale '{SourcePath}' at canonical path '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}): canonical original '{CanonicalOriginal}' is missing or differs from the row's original '{OldOriginal}'. Leaving the row and source untouched.",
                sourcePath,
                canonicalPath,
                chapter.FileName,
                chapter.Id,
                canonicalOriginal,
                oldOriginal
            );
            return AlternateUpscaleOutcome.Unverified;
        }

        string originalForComparison = Path.Combine(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.RelativePath
        );

        if (File.Exists(canonicalPath))
        {
            bool targetVerified = await PagesEqualSafeAsync(originalForComparison, canonicalPath);
            if (!targetVerified)
            {
                logger.LogWarning(
                    "Canonical upscaled archive '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive '{OriginalPath}'. Preserving both files, leaving source '{SourcePath}' untouched, and not adopting the canonical target.",
                    canonicalPath,
                    chapter.FileName,
                    chapter.Id,
                    originalForComparison,
                    sourcePath
                );
                return AlternateUpscaleOutcome.Unverified;
            }

            logger.LogWarning(
                "Canonical upscaled archive '{CanonicalPath}' was already present while relocating '{SourcePath}'. Adopting the verified canonical target and keeping the source untouched.",
                canonicalPath,
                sourcePath
            );
        }
        else
        {
            bool sourceVerified = await PagesEqualSafeAsync(originalForComparison, sourcePath);
            if (!sourceVerified)
            {
                logger.LogWarning(
                    "Alternate upscaled archive '{SourcePath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive '{OriginalPath}'. Leaving it untouched at its current path and leaving IsUpscaled unchanged.",
                    sourcePath,
                    chapter.FileName,
                    chapter.Id,
                    originalForComparison
                );
                return AlternateUpscaleOutcome.Unverified;
            }

            if (
                !await MoveUpscaledFileIntoLibraryAsync(
                    context,
                    chapter.Manga.Library,
                    scanCache,
                    chapter.Id,
                    sourcePath,
                    canonicalRelative,
                    canonicalPath,
                    cancellationToken
                )
            )
            {
                logger.LogWarning(
                    "Failed to relocate alternate upscaled archive from '{SourcePath}' to '{CanonicalPath}'.",
                    sourcePath,
                    canonicalPath
                );
                return AlternateUpscaleOutcome.MoveFailed;
            }

            logger.LogInformation(
                "Relocated upscaled archive for chapter {chapterFileName} ({chapterId}) from '{SourcePath}' to canonical path '{CanonicalPath}'.",
                chapter.FileName,
                chapter.Id,
                sourceRelative,
                canonicalRelative
            );
        }

        MetadataEnsureResult metadataResult = await EnsureArchiveMetadataAsync(
            canonicalPath,
            chapter.Manga.PrimaryTitle,
            context,
            chapter.Manga.Library,
            scanCache,
            chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken
        );
        if (!metadataResult.IsSatisfied)
        {
            logger.LogWarning(
                "Could not ensure metadata for relocated alternate upscaled archive '{CanonicalPath}' of chapter {chapterFileName} ({chapterId}): {Reason}. Preserving the archive and leaving IsUpscaled unchanged.",
                canonicalPath,
                chapter.FileName,
                chapter.Id,
                metadataResult.Reason
            );
            return AlternateUpscaleOutcome.MetadataFailed;
        }

        (OriginalArchiveIndex? rowIndex, LibraryScanCache.LibraryMutationCommitEpoch? rowEpoch) =
            await EnsureMutationEpochAsync(
                context,
                chapter.Manga.Library,
                scanCache,
                cancellationToken
            );
        if (rowIndex is null || rowEpoch is null)
        {
            logger.LogWarning(
                "Preserving alternate upscale adoption for chapter {chapterFileName} ({chapterId}) because a fresh complete original archive index under the library mutation gate is unavailable.",
                chapter.FileName,
                chapter.Id
            );
            return AlternateUpscaleOutcome.MetadataFailed;
        }

        ActivateMutationBatchContext(rowEpoch);
        try
        {
            if (!string.Equals(chapter.RelativePath, canonicalRelative, StringComparison.Ordinal))
            {
                chapter.RelativePath = canonicalRelative;
            }

            if (profileDto != null)
            {
                await AssignUpscalerProfileFromDtoAsync(
                    context,
                    chapter,
                    profileDto,
                    cancellationToken
                );
            }

            chapter.IsUpscaled = true;
            int relocatedChapterId = chapter.Id;
            int relocatedMangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga.Id;
            rowEpoch.Batch.MarkMutationStarting();
            try
            {
                await PersistChapterMutationsAsync(context, chapter, rowGuard, cancellationToken);
            }
            catch
            {
                InvalidateSharedOriginalIndex(chapter.Manga.Library, scanCache);
                rowEpoch.Poison();
                throw;
            }

            // The relocated upscaled archive is canonical now: sync its marker into per-page rows
            // (best effort; the archive and marker are the source of truth).
            await TrySyncChapterUpscaleRowsAsync(
                relocatedChapterId,
                canonicalPath,
                cancellationToken
            );

            await PublishChapterOriginalIndexUpdateAsync(
                context,
                chapter.Manga.Library,
                scanCache,
                relocatedChapterId,
                relocatedMangaId,
                chapter.RelativePath,
                chapter.FileName,
                cancellationToken
            );
            return AlternateUpscaleOutcome.Relocated;
        }
        finally
        {
            await DisposeTransientEpochAsync(rowEpoch);
        }
    }

    private static async Task AssignUpscalerProfileFromDtoAsync(
        ApplicationDbContext context,
        Chapter chapter,
        UpscalerProfileJsonDto dto,
        CancellationToken cancellationToken
    )
    {
        var profile = await context.UpscalerProfiles.FirstOrDefaultAsync(
            p =>
                p.Name == dto.Name
                && p.UpscalerMethod == dto.UpscalerMethod
                && (int)p.ScalingFactor == dto.ScalingFactor,
            cancellationToken
        );
        if (profile != null)
        {
            chapter.UpscalerProfileId = profile.Id;
        }
    }

    private async Task<IntegrityCheckResult> CheckUpscaledArchiveValidity(
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null
    )
    {
        return await CheckUpscaledArchiveValidity(dbContext, chapter, cancellationToken, scanCache);
    }

    private async Task<IntegrityCheckResult> CheckUpscaledArchiveValidity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null,
        ArchiveInspection? originalInspection = null,
        ChapterRowGuard? rowGuard = null
    )
    {
        try
        {
            if (chapter.UpscaledFullPath == null)
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing a path. Marking as not upscaled.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                chapter.IsUpscaled = false;
                await PersistChapterMutationsAsync(
                    context,
                    chapter,
                    rowGuard,
                    cancellationToken ?? CancellationToken.None
                );
                // The chapter is genuinely not upscaled anymore: its per-page rows must not survive.
                await TryClearChapterUpscaleRowsAsync(
                    chapter.Id,
                    cancellationToken ?? CancellationToken.None
                );
                return IntegrityCheckResult.Missing;
            }

            if (!File.Exists(chapter.UpscaledFullPath))
            {
                if (chapter.IsUpscaled)
                {
                    logger.LogWarning(
                        "Upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing. Marking as not upscaled.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                    chapter.IsUpscaled = false;
                    await PersistChapterMutationsAsync(
                        context,
                        chapter,
                        rowGuard,
                        cancellationToken ?? CancellationToken.None
                    );
                    // The upscaled archive is gone: its per-page rows must not survive.
                    await TryClearChapterUpscaleRowsAsync(
                        chapter.Id,
                        cancellationToken ?? CancellationToken.None
                    );
                    return IntegrityCheckResult.Missing;
                }

                // Two missing archives must never compare as a valid upscale.
                return IntegrityCheckResult.Ok;
            }

            // Guard before any comparison, metadata read/write, repair scheduling, adoption or
            // deletion: a symlinked/aliased upscaled path (or one that resolves to an original
            // archive) must never be classified or mutated as an upscale.
            if (
                await ShouldRefuseUpscaledArchiveAsOriginalAliasAsync(
                    context,
                    chapter,
                    chapter.UpscaledFullPath,
                    cancellationToken ?? CancellationToken.None,
                    scanCache
                )
            )
            {
                logger.LogWarning(
                    "Refusing to verify upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as an original archive or is an original archive path. Preserving the files and leaving IsUpscaled unchanged.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle,
                    chapter.UpscaledFullPath
                );
                return IntegrityCheckResult.Invalid;
            }

            // One open answers the extension preflight, the page comparison and the metadata read
            // for a readable upscaled archive; unreadable paths keep their previous per-service
            // reads and logging.
            CancellationToken upscaledCt = cancellationToken ?? CancellationToken.None;
            ArchiveInspection upscaledInspection = await _archiveInspector.InspectAsync(
                chapter.UpscaledFullPath,
                sniffImageFormats: _fixImageExtensions,
                upscaledCt
            );

            // Fix image extensions in upscaled file if needed and enabled in configuration
            bool upscaledExtensionsFixed = false;
            bool upscaledRequiresExtensionFix = upscaledInspection.Opened
                ? upscaledInspection.RequiresImageExtensionFix
                : ArchiveRequiresImageExtensionFix(chapter.UpscaledFullPath);
            if (_fixImageExtensions && upscaledRequiresExtensionFix)
            {
                try
                {
                    Library? extensionLibrary = chapter.Manga?.Library;
                    if (
                        extensionLibrary is not null
                        && await TryFixImageExtensionsGuardedAsync(
                            chapter.UpscaledFullPath,
                            context,
                            extensionLibrary,
                            scanCache,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            "upscaled chapter",
                            cancellationToken ?? CancellationToken.None
                        )
                    )
                    {
                        logger.LogInformation(
                            "Fixed image file extensions in upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle}.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga?.PrimaryTitle
                        );
                        upscaledExtensionsFixed = true;

                        // The repack renamed image entries inside the archive while preserving
                        // the marker: refresh the chapter's per-page rows from it (best effort).
                        await TrySyncChapterUpscaleRowsAsync(
                            chapter.Id,
                            chapter.UpscaledFullPath,
                            cancellationToken ?? CancellationToken.None
                        );
                    }
                }
                catch (OperationCanceledException)
                    when (cancellationToken is { IsCancellationRequested: true })
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to fix image extensions in upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle}. Continuing with other checks.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                }
            }

            if (
                await PagesEqualForHealthCheckAsync(
                    chapter.NotUpscaledFullPath,
                    chapter.UpscaledFullPath,
                    upscaledInspection,
                    originalInspection,
                    upscaledCt
                )
            )
            {
                (ExtractedMetadata? metadata, bool metadataReadFailed) =
                    await TryReadUpscaledMetadataForHealthCheckAsync(
                        upscaledInspection,
                        chapter.UpscaledFullPath
                    );
                if (metadataReadFailed || metadata is null)
                {
                    logger.LogWarning(
                        "Could not read ComicInfo.xml metadata from upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle}; the upscaled archive metadata is corrupt or unreadable. Preserving the archive, leaving IsUpscaled unchanged and reporting the chapter as invalid.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle
                    );
                    await TryScheduleIntegrityRecoveryAsync(
                        context,
                        chapter.Manga?.Library,
                        cancellationToken ?? CancellationToken.None
                    );
                    return IntegrityCheckResult.Invalid;
                }

                bool metadataCorrected = false;
                if (
                    !CheckMetadata(
                        metadata,
                        chapter.Manga?.PrimaryTitle ?? string.Empty,
                        out var correctedMetadata
                    )
                )
                {
                    logger.LogWarning(
                        "Metadata of upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} is incorrect. Correcting.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle
                    );
                    Library? metadataLibrary = chapter.Manga?.Library;
                    if (metadataLibrary is null)
                    {
                        return IntegrityCheckResult.Invalid;
                    }

                    MetadataEnsureResult metadataResult = await EnsureArchiveMetadataAsync(
                        chapter.UpscaledFullPath,
                        chapter.Manga?.PrimaryTitle ?? string.Empty,
                        context,
                        metadataLibrary,
                        scanCache,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        cancellationToken ?? CancellationToken.None
                    );
                    if (!metadataResult.IsSatisfied)
                    {
                        logger.LogWarning(
                            "Could not correct metadata of upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle}: {Reason}. Preserving the archive and reporting the chapter as invalid.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga?.PrimaryTitle,
                            metadataResult.Reason
                        );
                        return IntegrityCheckResult.Invalid;
                    }

                    metadataCorrected = true;
                }

                if (chapter.IsUpscaled)
                {
                    return (upscaledExtensionsFixed || metadataCorrected)
                        ? IntegrityCheckResult.Corrected
                        : IntegrityCheckResult.Ok;
                }

                logger.LogInformation(
                    "A seemingly valid upscale was found for {chapterFileName}({chapterId}) of {seriesTitle}. Marking chapter as upscaled.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga?.PrimaryTitle
                );
                chapter.IsUpscaled = true;
                await PersistChapterMutationsAsync(
                    context,
                    chapter,
                    rowGuard,
                    cancellationToken ?? CancellationToken.None
                );
                // The chapter is upscaled now: sync its marker into per-page rows (best effort).
                await TrySyncChapterUpscaleRowsAsync(
                    chapter.Id,
                    chapter.UpscaledFullPath,
                    cancellationToken ?? CancellationToken.None
                );
                return IntegrityCheckResult.Corrected;
            }
            else
            {
                // Analyze the differences to see if repair is possible
                PageDifferenceResult differences =
                    await metadataHandling.AnalyzePageDifferencesAsync(
                        chapter.NotUpscaledFullPath,
                        chapter.UpscaledFullPath
                    );

                // An unreadable archive is not repairable, but it must not fall through to deletion:
                // a periodic scan deleting a valid upscale because a source was momentarily locked or
                // half-written would destroy the user's work. Corrupt is terminal; ReadFailed skips.
                if (differences.Corrupt || differences.ReadFailed)
                {
                    logger.LogWarning(
                        "Could not analyze the archives of upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} ({reason}); skipping without deleting the upscale.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle,
                        differences.Corrupt ? "corrupt" : "unreadable"
                    );
                    return differences.Corrupt
                        ? IntegrityCheckResult.Invalid
                        : IntegrityCheckResult.MaybeInProgress;
                }

                if (differences.CanRepair)
                {
                    logger.LogInformation(
                        "Upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} has integrity issues but can be repaired. Missing pages: {missingCount}, Extra pages: {extraCount}. Scheduling repair task.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle,
                        differences.MissingPages.Count,
                        differences.ExtraPages.Count
                    );

                    // Check if a repair task is already queued for this chapter to avoid duplicates
                    bool hasExistingRepairTask = await HasExistingRepairTaskAsync(
                        context,
                        chapter.Id,
                        cancellationToken ?? CancellationToken.None
                    );

                    if (!hasExistingRepairTask)
                    {
                        // Schedule repair task instead of deleting
                        if (chapter.Manga?.EffectiveUpscalerProfile != null)
                        {
                            await taskScheduler.EnqueueRepairJobAsync(
                                chapter.Id,
                                chapter.Manga.EffectiveUpscalerProfile.Id,
                                chapter.FileName,
                                origin: "IntegrityCheck",
                                cancellationToken: cancellationToken ?? CancellationToken.None
                            );

                            logger.LogInformation(
                                "Scheduled repair task for chapter {chapterFileName} ({chapterId}) of {seriesTitle}",
                                chapter.FileName,
                                chapter.Id,
                                chapter.Manga.PrimaryTitle
                            );

                            return IntegrityCheckResult.Corrected;
                        }
                        else
                        {
                            logger.LogWarning(
                                "Cannot schedule repair for chapter {chapterFileName} ({chapterId}) of {seriesTitle} - no upscaler profile available",
                                chapter.FileName,
                                chapter.Id,
                                chapter.Manga?.PrimaryTitle
                            );
                        }
                    }
                    else
                    {
                        logger.LogDebug(
                            "Repair task already exists for chapter {chapterFileName} ({chapterId}) of {seriesTitle}",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga?.PrimaryTitle
                        );
                        return IntegrityCheckResult.MaybeInProgress;
                    }
                }
                else
                {
                    logger.LogWarning(
                        "Upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} has integrity issues that cannot be repaired. Will fall back to deletion.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle
                    );
                }

                throw new InvalidDataException(localizer["Error_UpscaledChapterPageCountMismatch"]);
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken is { IsCancellationRequested: true })
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "An invalid upscale was found for {chapterFileName} ({chapterId}) of {seriesTitle}. Attempting repair before deletion.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            try
            {
                if (
                    await ShouldRefuseUpscaledArchiveAsOriginalAliasAsync(
                        context,
                        chapter,
                        chapter.UpscaledFullPath,
                        cancellationToken ?? CancellationToken.None,
                        scanCache
                    )
                )
                {
                    logger.LogWarning(
                        "Refusing to verify upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as an original archive or is an original archive path. Preserving the files and leaving IsUpscaled unchanged.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle,
                        chapter.UpscaledFullPath
                    );
                    return IntegrityCheckResult.Invalid;
                }

                // Try to analyze differences one more time in case the exception was from something else
                PageDifferenceResult differences =
                    await metadataHandling.AnalyzePageDifferencesAsync(
                        chapter.NotUpscaledFullPath,
                        chapter.UpscaledFullPath
                    );

                // As above: never delete on an unreadable archive. Corrupt is terminal; ReadFailed
                // skips this scan.
                if (differences.Corrupt || differences.ReadFailed)
                {
                    logger.LogWarning(
                        "Could not analyze the archives of chapter {chapterFileName} ({chapterId}) of {seriesTitle} ({reason}); skipping without deleting the upscale.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle,
                        differences.Corrupt ? "corrupt" : "unreadable"
                    );
                    return differences.Corrupt
                        ? IntegrityCheckResult.Invalid
                        : IntegrityCheckResult.MaybeInProgress;
                }

                if (differences.AreEqual)
                {
                    logger.LogInformation(
                        "Re-analysis of upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} found matching page sets. Treating the upscale as valid instead of deleting it.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle
                    );
                    if (!chapter.IsUpscaled)
                    {
                        chapter.IsUpscaled = true;
                        await PersistChapterMutationsAsync(
                            context,
                            chapter,
                            rowGuard,
                            cancellationToken ?? CancellationToken.None
                        );
                        // The chapter is upscaled now: sync its marker into per-page rows
                        // (best effort; the archive and marker are the source of truth).
                        await TrySyncChapterUpscaleRowsAsync(
                            chapter.Id,
                            chapter.UpscaledFullPath,
                            cancellationToken ?? CancellationToken.None
                        );
                        return IntegrityCheckResult.Corrected;
                    }

                    return IntegrityCheckResult.Ok;
                }

                if (differences.CanRepair && chapter.Manga?.EffectiveUpscalerProfile != null)
                {
                    // Check if a repair task is already queued for this chapter
                    bool hasExistingRepairTask = await HasExistingRepairTaskAsync(
                        context,
                        chapter.Id,
                        cancellationToken ?? CancellationToken.None
                    );

                    if (!hasExistingRepairTask)
                    {
                        await taskScheduler.EnqueueRepairJobAsync(
                            chapter.Id,
                            chapter.Manga.EffectiveUpscalerProfile.Id,
                            chapter.FileName,
                            origin: "IntegrityCheck",
                            cancellationToken: cancellationToken ?? CancellationToken.None
                        );

                        logger.LogInformation(
                            "Scheduled repair task for damaged chapter {chapterFileName} ({chapterId}) of {seriesTitle}",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle
                        );

                        return IntegrityCheckResult.Corrected;
                    }
                    else
                    {
                        logger.LogDebug(
                            "Repair task already exists for damaged chapter {chapterFileName} ({chapterId}) of {seriesTitle}",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle
                        );
                        return IntegrityCheckResult.MaybeInProgress;
                    }
                }

                // Fall back to deletion if repair is not possible
                logger.LogWarning(
                    "Cannot repair chapter {chapterFileName} ({chapterId}) of {seriesTitle}. Falling back to deletion.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga?.PrimaryTitle
                );

                string? invalidUpscaledFullPath = chapter.UpscaledFullPath;
                bool invalidArchivePreserved = false;
                if (
                    !string.IsNullOrEmpty(chapter.Manga?.Library?.UpscaledLibraryPath)
                    && invalidUpscaledFullPath is not null
                    && File.Exists(invalidUpscaledFullPath)
                )
                {
                    Library invalidLibrary = chapter.Manga.Library;
                    bool deleted = await TryDeleteArchiveGuardedAsync(
                        invalidUpscaledFullPath,
                        invalidLibrary.UpscaledLibraryPath!,
                        context,
                        invalidLibrary,
                        scanCache,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        "invalid upscaled archive removal",
                        cancellationToken ?? CancellationToken.None
                    );
                    if (!deleted)
                    {
                        invalidArchivePreserved = true;
                        logger.LogWarning(
                            "Refusing to delete invalid upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as the original archive or could not be verified safe to delete. Preserving it.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga?.PrimaryTitle,
                            invalidUpscaledFullPath
                        );
                    }
                }

                if (invalidArchivePreserved)
                {
                    return IntegrityCheckResult.Invalid;
                }

                if (chapter.IsUpscaled)
                {
                    chapter.IsUpscaled = false;
                    await PersistChapterMutationsAsync(
                        context,
                        chapter,
                        rowGuard,
                        cancellationToken ?? CancellationToken.None
                    );
                    // The invalid upscaled archive was removed (or refused): the chapter is not
                    // upscaled anymore, so its per-page rows must not survive.
                    await TryClearChapterUpscaleRowsAsync(
                        chapter.Id,
                        cancellationToken ?? CancellationToken.None
                    );
                }

                return IntegrityCheckResult.Invalid;
            }
            catch (OperationCanceledException)
                when (cancellationToken is { IsCancellationRequested: true })
            {
                throw;
            }
            catch (Exception ex2)
            {
                logger.LogError(
                    ex2,
                    "Failed to repair or delete invalid upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle}.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                return IntegrityCheckResult.Invalid;
            }
        }
    }

    // Process a single chapter by ID with its own DbContext for safe parallelization
    internal async Task<bool> ProcessChapterByIdAsync(
        int chapterId,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        await using ApplicationDbContext context = await dbContextFactory.CreateDbContextAsync(
            cancellationToken
        );

        // Load the chapter graph as a detached snapshot (same includes as the batch preload) so
        // the checks and the validated write path share one shape.
        Chapter? chapterSnapshot = await WithIntegrityChapterGraph(context.Chapters.AsNoTracking())
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        return await ProcessChapterByIdAsync(chapterSnapshot, cancellationToken, scanCache);
    }

    // Process a single chapter from its preloaded snapshot. The snapshot graph is owned by this
    // worker and is never tracked; the fresh per-worker context serves only the checks' required
    // queries and the validated writes, and a tracked DbContext is never shared between parallel
    // workers. Before any mutation is persisted the live row must still match the pristine snapshot
    // state in the conditional update's predicate, so a concurrent change is never overwritten.
    internal async Task<bool> ProcessChapterByIdAsync(
        Chapter? chapterSnapshot,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        if (chapterSnapshot == null)
        {
            // Nothing to do; treat as no changes
            return false;
        }

        await using ApplicationDbContext context = await dbContextFactory.CreateDbContextAsync(
            cancellationToken
        );

        ChapterRowGuard rowGuard = ChapterRowGuard.Capture(chapterSnapshot);

        try
        {
            var chapterInspections = new ChapterArchiveInspectionSlot();
            IntegrityCheckResult origIntegrity = await CheckOriginalIntegrity(
                context,
                chapterSnapshot,
                cancellationToken,
                scanCache,
                chapterInspections,
                rowGuard
            );
            var upscaledIntegrity = IntegrityCheckResult.Ok;
            if (
                origIntegrity != IntegrityCheckResult.Missing
                && origIntegrity != IntegrityCheckResult.Invalid
                && origIntegrity != IntegrityCheckResult.MaybeInProgress
            )
            {
                upscaledIntegrity = await CheckUpscaledIntegrity(
                    context,
                    chapterSnapshot,
                    cancellationToken,
                    scanCache,
                    chapterInspections.Original,
                    rowGuard
                );
            }

            return (
                origIntegrity != IntegrityCheckResult.Ok
                || upscaledIntegrity != IntegrityCheckResult.Ok
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An error occurred while checking integrity of chapter {chapterId}.",
                chapterSnapshot.Id
            );
            return true; // conservative: treat as needing attention
        }
    }

    /// <summary>Number of chapter ids loaded per snapshot batch during an integrity scan.</summary>
    private const int ChapterSnapshotBatchSize = 128;

    /// <summary>
    /// Applies the chapter graph includes that the per-chapter integrity load used, so preloaded
    /// snapshots and single-chapter loads expose identical data to the checks.
    /// </summary>
    private static IQueryable<Chapter> WithIntegrityChapterGraph(IQueryable<Chapter> query) =>
        query
            .Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.Manga)
                .ThenInclude(m => m.UpscalerProfilePreference)
            .Include(c => c.UpscalerProfile);

    /// <summary>
    /// Preloads the chapter graphs for <paramref name="chapterIds" /> as detached AsNoTracking
    /// snapshots in bounded id batches. Each snapshot is owned by one parallel worker, which
    /// reads from it and validates the live row against it before writing.
    /// </summary>
    private async Task<Dictionary<int, Chapter>> LoadChapterSnapshotsByIdsAsync(
        List<int> chapterIds,
        CancellationToken cancellationToken
    )
    {
        Dictionary<int, Chapter> snapshots = new(chapterIds.Count);
        for (
            int batchStart = 0;
            batchStart < chapterIds.Count;
            batchStart += ChapterSnapshotBatchSize
        )
        {
            List<int> idBatch = chapterIds.GetRange(
                batchStart,
                Math.Min(ChapterSnapshotBatchSize, chapterIds.Count - batchStart)
            );
            List<Chapter> batch = await WithIntegrityChapterGraph(dbContext.Chapters.AsNoTracking())
                .Where(c => idBatch.Contains(c.Id))
                .ToListAsync(cancellationToken);
            foreach (Chapter snapshot in batch)
            {
                snapshots[snapshot.Id] = snapshot;
            }
        }

        return snapshots;
    }

    /// <summary>
    /// Persists the chapter-row mutations a snapshot-mode worker accumulated on its detached
    /// graph. The fresh per-worker context is used only here and for the checks' required
    /// queries: the write is a single conditional update whose predicate matches every guarded
    /// field of the row at this worker's last committed state, so a concurrent change between
    /// persists is never overwritten. A null guard means the chapter is tracked by the caller's
    /// context (single-chapter scan paths), which keeps the plain save. The guarded predicate
    /// is shared with <see cref="ChapterRowWriteGuard.BuildGuardedRowQuery" />; tracked-state
    /// handling, the updated column set and the failure channel stay specific to integrity
    /// recovery.
    /// </summary>
    internal async Task PersistChapterMutationsAsync(
        ApplicationDbContext context,
        Chapter chapter,
        ChapterRowGuard? rowGuard,
        CancellationToken cancellationToken
    )
    {
        if (rowGuard is null)
        {
            await context.SaveChangesAsync(cancellationToken);
            return;
        }

        // Drop any previously tracked copy of this row first: EF identity resolution would
        // otherwise return that stale instance on a later persist and the guard would compare
        // against this worker's own last save instead of the live database row.
        foreach (
            EntityEntry<Chapter> tracked in context
                .ChangeTracker.Entries<Chapter>()
                .Where(entry => entry.Entity.Id == chapter.Id)
                .ToList()
        )
        {
            tracked.State = EntityState.Detached;
        }

        // The shared helper keeps this six-field predicate identical to the worker mark guard;
        // this path still differs intentionally: it detaches stale tracked copies above, updates
        // RelativePath/IsUpscaled/UpscalerProfileId, and reports conflicts as an
        // InvalidOperationException through RefuseChapterRowWriteAsync.
        IQueryable<Chapter> guardedRows = ChapterRowWriteGuard.BuildGuardedRowQuery(
            context,
            rowGuard.Id,
            rowGuard.MangaId,
            rowGuard.FileName,
            rowGuard.RelativePath,
            rowGuard.IsUpscaled,
            rowGuard.UpscalerProfileId
        );

        string targetRelativePath = chapter.RelativePath;
        bool targetIsUpscaled = chapter.IsUpscaled;
        int? targetUpscalerProfileId = chapter.UpscalerProfileId;

        bool noOp =
            string.Equals(targetRelativePath, rowGuard.RelativePath, StringComparison.Ordinal)
            && targetIsUpscaled == rowGuard.IsUpscaled
            && targetUpscalerProfileId == rowGuard.UpscalerProfileId;

        if (noOp)
        {
            // No field would change, so there is nothing to write (and ModifiedAt must not be
            // bumped), but the row must still exist and still match the guard.
            if (!await guardedRows.AnyAsync(cancellationToken))
            {
                throw await RefuseChapterRowWriteAsync(context, chapter.Id, cancellationToken);
            }

            rowGuard.Commit(chapter);
            return;
        }

        bool skipTimestampUpdates = context.SkipTimestampUpdates;
        DateTime modifiedAt = DateTime.UtcNow;
        int affected = await guardedRows.ExecuteUpdateAsync(
            setters =>
            {
                setters
                    .SetProperty(c => c.RelativePath, targetRelativePath)
                    .SetProperty(c => c.IsUpscaled, targetIsUpscaled)
                    .SetProperty(c => c.UpscalerProfileId, targetUpscalerProfileId);
                if (!skipTimestampUpdates)
                {
                    setters.SetProperty(c => c.ModifiedAt, modifiedAt);
                }
            },
            cancellationToken
        );

        if (affected != 1)
        {
            throw await RefuseChapterRowWriteAsync(context, chapter.Id, cancellationToken);
        }

        rowGuard.Commit(chapter);
    }

    /// <summary>
    /// Best-effort clear of a chapter's durable per-page upscale rows after an integrity
    /// transition made it genuinely not-upscaled (or removed its upscaled archive). The archive
    /// and marker remain the source of truth: a failure is logged and never aborts the scan.
    /// </summary>
    private async Task TryClearChapterUpscaleRowsAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        if (upscaleMetadataService is null || chapterId <= 0)
        {
            return;
        }

        try
        {
            await upscaleMetadataService.ClearChapterPageMetadataAsync(
                chapterId,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to clear the per-page upscale rows of chapter {ChapterId} after an integrity transition; the rows stay stale until the next sync.",
                chapterId
            );
        }
    }

    /// <summary>
    /// Best-effort sync of a chapter's archive marker into its durable per-page rows after an
    /// integrity transition that established or changed its upscaled archive. A failure is
    /// logged and never aborts the scan; the marker/backfill re-syncs later.
    /// </summary>
    private async Task TrySyncChapterUpscaleRowsAsync(
        int chapterId,
        string? archivePath,
        CancellationToken cancellationToken
    )
    {
        if (upscaleSyncService is null || chapterId <= 0 || string.IsNullOrWhiteSpace(archivePath))
        {
            return;
        }

        try
        {
            ChapterUpscaleSyncResult syncResult = await upscaleSyncService.SyncChapterAsync(
                chapterId,
                archivePath,
                cancellationToken
            );
            if (
                syncResult.Outcome
                is not (
                    ChapterUpscaleSyncOutcome.Synced
                    or ChapterUpscaleSyncOutcome.LegacyMarker
                    or ChapterUpscaleSyncOutcome.NoMarker
                )
            )
            {
                logger.LogWarning(
                    "Chapter {ChapterId}'s marker sync after an integrity transition at {ArchivePath} concluded {Outcome}: {Error}",
                    chapterId,
                    archivePath,
                    syncResult.Outcome,
                    syncResult.ErrorMessage
                );
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to sync the marker of chapter {ChapterId} at {ArchivePath} into per-page rows after an integrity transition; the archive and marker are intact.",
                chapterId,
                archivePath
            );
        }
    }

    /// <summary>
    /// Builds the fail-closed refusal for a guarded chapter write whose live row no longer matches
    /// the guard, distinguishing a removed row from a changed one and logging the same warning.
    /// </summary>
    private async Task<InvalidOperationException> RefuseChapterRowWriteAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        Chapter? row = await context
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);
        string message =
            row == null
                ? $"Refusing to persist integrity changes for chapter {chapterId}: the row was removed after the scan snapshot was loaded."
                : $"Refusing to persist integrity changes for chapter {chapterId}: the row changed since the scan snapshot was loaded (current RelativePath '{row.RelativePath}').";
        logger.LogWarning("{Message}", message);
        return new InvalidOperationException(message);
    }

    /// <summary>
    /// Pristine scalar state of one chapter row, captured from its AsNoTracking scan snapshot
    /// before any integrity check runs. A snapshot-mode worker validates the live row against
    /// this state before persisting its mutations, so a concurrent change is never overwritten;
    /// after a successful write the guard advances to the values this worker committed, so later
    /// writes by the same worker still validate against the state they last saw.
    /// </summary>
    internal sealed class ChapterRowGuard
    {
        private readonly int _id;
        private readonly int _mangaId;
        private readonly string _fileName;
        private string _relativePath;
        private bool _isUpscaled;
        private int? _upscalerProfileId;

        private ChapterRowGuard(Chapter chapter)
        {
            _id = chapter.Id;
            _mangaId = chapter.MangaId;
            _fileName = chapter.FileName;
            _relativePath = chapter.RelativePath;
            _isUpscaled = chapter.IsUpscaled;
            _upscalerProfileId = chapter.UpscalerProfileId;
        }

        public static ChapterRowGuard Capture(Chapter chapter) => new(chapter);

        internal int Id => _id;

        internal int MangaId => _mangaId;

        internal string FileName => _fileName;

        internal string RelativePath => _relativePath;

        internal bool IsUpscaled => _isUpscaled;

        internal int? UpscalerProfileId => _upscalerProfileId;

        public bool Matches(Chapter row) =>
            row.Id == _id
            && row.MangaId == _mangaId
            && string.Equals(row.FileName, _fileName, StringComparison.Ordinal)
            && string.Equals(row.RelativePath, _relativePath, StringComparison.Ordinal)
            && row.IsUpscaled == _isUpscaled
            && row.UpscalerProfileId == _upscalerProfileId;

        public void Commit(Chapter mutated)
        {
            _relativePath = mutated.RelativePath;
            _isUpscaled = mutated.IsUpscaled;
            _upscalerProfileId = mutated.UpscalerProfileId;
        }
    }

    private static async Task<bool> HasExistingUpscaleTaskAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<UpscaleTask>(
                context,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    private static async Task<bool> HasExistingRepairTaskAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<RepairUpscaleTask>(
                context,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    private static async Task<bool> HasExistingDetectionTaskAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<DetectSplitCandidatesTask>(
                context,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    private async Task<bool> MoveUpscaledFileIntoLibraryAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int ownerChapterId,
        string sourcePath,
        string targetRelativePath,
        string targetPath,
        CancellationToken cancellationToken
    )
    {
        if (ArchiveFileSafety.MayReferToSamePath(sourcePath, targetPath))
        {
            return File.Exists(targetPath);
        }

        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            return false;
        }

        if (
            !await EnsureRootAllowsMutationAsync(
                library,
                "upscaled archive move",
                scanCache,
                cancellationToken
            )
        )
        {
            return false;
        }

        (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
        if (epochIndex is null || epoch is null)
        {
            logger.LogWarning(
                "Refusing to move upscaled archive '{SourcePath}' to '{TargetPath}': a fresh complete original archive index under the library mutation gate is unavailable.",
                sourcePath,
                targetPath
            );
            scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
            return false;
        }

        ActivateMutationBatchContext(epoch);
        try
        {
            bool EvaluatePaths(OriginalArchiveIndex currentIndex) =>
                EvaluateOriginalGuard(
                    currentIndex,
                    sourcePath,
                    ownerChapterId,
                    operationTargetsOwnOriginal: false,
                    "upscaled archive move"
                )
                && EvaluateOriginalGuard(
                    currentIndex,
                    targetPath,
                    ownerChapterId,
                    operationTargetsOwnOriginal: false,
                    "upscaled archive move"
                );

            if (!EvaluatePaths(epochIndex))
            {
                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
                epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                return false;
            }

            // Path gate + permit are acquired after the epoch's library gate.
            using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                [sourcePath, targetPath],
                cancellationToken
            );
            using IDisposable permit = ArchiveMutationPermit.CreateScope([sourcePath, targetPath]);
            OriginalArchiveIndex? currentIndex = epoch.CurrentIndex;
            if (currentIndex is null || !EvaluatePaths(currentIndex))
            {
                epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                return false;
            }

            string? movedConflict = FindFirstMovedOriginalConflict(
                epoch,
                currentIndex,
                ownerChapterId,
                (sourcePath, false),
                (targetPath, false)
            );
            if (movedConflict is not null)
            {
                logger.LogWarning(
                    "Refusing to move upscaled archive '{SourcePath}' to '{TargetPath}': {Reason}.",
                    sourcePath,
                    targetPath,
                    movedConflict
                );
                return false;
            }

            bool sourceUnderKnownRoot =
                Path.IsPathRooted(sourcePath)
                && (
                    ArchiveFileSafety.IsStrictlyUnderDirectory(
                        sourcePath,
                        library.UpscaledLibraryPath
                    )
                    || (
                        !string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
                        && ArchiveFileSafety.IsStrictlyUnderDirectory(
                            sourcePath,
                            library.NotUpscaledLibraryPath
                        )
                    )
                );
            bool targetUnderUpscaledRoot =
                Path.IsPathRooted(targetPath)
                && ArchiveFileSafety.IsStrictlyUnderDirectory(
                    targetPath,
                    library.UpscaledLibraryPath
                );
            if (!sourceUnderKnownRoot || !targetUnderUpscaledRoot)
            {
                logger.LogWarning(
                    "Refusing to move upscaled archive '{SourcePath}' to '{TargetPath}': source or target is not strictly inside its configured library root.",
                    sourcePath,
                    targetPath
                );
                epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                return false;
            }

            if (
                ArchiveFileSafety.ClassifyPathIdentity(sourcePath, targetPath)
                != PathIdentity.Different
            )
            {
                logger.LogWarning(
                    "Refusing to move upscaled archive '{SourcePath}' to '{TargetPath}': the paths could not be proven distinct directory entries.",
                    sourcePath,
                    targetPath
                );
                epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                return false;
            }

            if (!File.Exists(sourcePath) || File.Exists(targetPath))
            {
                logger.LogWarning(
                    "Refusing to move upscaled archive '{SourcePath}' to '{TargetPath}': the source must exist ({SourceExists}) and the target must be absent ({TargetExists}).",
                    sourcePath,
                    targetPath,
                    File.Exists(sourcePath),
                    File.Exists(targetPath)
                );
                epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                return false;
            }

            try
            {
                epoch.Batch.MarkMutationStarting();
                await chapterProcessingService.MoveUpscaledFileToLibraryAsync(
                    sourcePath,
                    library,
                    targetRelativePath,
                    cancellationToken,
                    epoch.Batch,
                    currentIndex
                );
                MarkSafetyArtifactsDirty(library, scanCache);
                scanCache?.ApplySuccessfulFileMove(sourcePath, targetPath);
                epoch.ApplyFileMove(sourcePath, targetPath);
                CleanupEmptyDirectoriesAfterGuardedMutation(library, sourcePath, libraryRoot: null);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                MarkSafetyArtifactsDirty(library, scanCache);
                epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
                throw;
            }
            catch (Exception ex)
            {
                MarkSafetyArtifactsDirty(library, scanCache);
                epoch.InvalidateFilenameMapsForPaths(sourcePath, targetPath);
                if (!File.Exists(sourcePath) || File.Exists(targetPath))
                {
                    epoch.Poison();
                }

                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, targetPath);
                logger.LogWarning(
                    ex,
                    "Failed to move upscaled file from {SourcePath} to {TargetPath} via ChapterProcessingService.",
                    sourcePath,
                    targetPath
                );
                return false;
            }
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }
    }

    private static void InvalidateSharedOriginalIndex(
        Library? library,
        LibraryScanCache? scanCache,
        OriginalArchiveIndex? index = null
    ) => LibraryScanCache.InvalidateSharedOriginalIndex(library, scanCache, index);

    private Task<OriginalArchiveIndex> GetOriginalArchiveIndexAsync(
        ApplicationDbContext context,
        Library library,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache
    ) =>
        LibraryScanCache.GetOriginalArchiveIndexAsync(
            context,
            library,
            cancellationToken,
            scanCache
        );

    private async Task<List<Manga>> GetLibraryGraphAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    )
    {
        if (scanCache is null)
        {
            return await context
                .MangaSeries.Include(m => m.OtherTitles)
                .AsNoTracking()
                .Where(m => m.LibraryId == library.Id)
                .ToListAsync(cancellationToken);
        }

        return await scanCache.GetLibraryGraphAsync(context, library, cancellationToken);
    }

    private async Task<IReadOnlyCollection<string>> GetOwnedSeriesTitlesAsync(
        ApplicationDbContext context,
        Manga manga,
        ILogger logger,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache,
        string? expectedTitle = null,
        Library? library = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        LibraryScanCache cache = scanCache ?? new LibraryScanCache(_counters);
        bool ownsCache = scanCache is null;
        try
        {
            HashSet<string> titles = await cache.GetOwnedSeriesTitlesBaseAsync(
                context,
                manga,
                logger,
                cancellationToken,
                library
            );
            if (!string.IsNullOrWhiteSpace(expectedTitle))
            {
                titles.Add(expectedTitle);
            }

            return titles;
        }
        finally
        {
            // Dispose the locally created cache; a caller-provided cache stays alive for the scan.
            if (ownsCache)
            {
                cache.Dispose();
            }
        }
    }

    private LibraryMutationEpochCoordinator MutationEpochCoordinator =>
        GetOrCreateMutationEpochCoordinator();

    private LibraryMutationEpochCoordinator GetOrCreateMutationEpochCoordinator()
    {
        LibraryMutationEpochCoordinator? coordinator = Volatile.Read(ref _mutationEpochCoordinator);
        if (coordinator is not null)
        {
            return coordinator;
        }

        lock (_mutationEpochCoordinatorSync)
        {
            coordinator = _mutationEpochCoordinator;
            if (coordinator is null)
            {
                coordinator = new LibraryMutationEpochCoordinator(
                    new LibraryMutationEpochContext(
                        this,
                        dbContext,
                        dbContextFactory,
                        logger,
                        _counters,
                        _testSeams
                    )
                );
                Volatile.Write(ref _mutationEpochCoordinator, coordinator);
            }

            return coordinator;
        }
    }

    private Task<(
        OriginalArchiveIndex? Index,
        LibraryScanCache.LibraryMutationCommitEpoch? Epoch
    )> EnsureMutationEpochAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        CancellationToken ct
    ) => MutationEpochCoordinator.EnsureMutationEpochAsync(context, library, scanCache, ct);

    private Task DisposeTransientEpochAsync(LibraryScanCache.LibraryMutationCommitEpoch? epoch) =>
        MutationEpochCoordinator.DisposeTransientEpochAsync(epoch);

    private void ActivateMutationBatchContext(LibraryScanCache.LibraryMutationCommitEpoch? epoch) =>
        MutationEpochCoordinator.ActivateMutationBatchContext(epoch);

    private void UpdateActiveEpochRowPathForChapter(
        Library library,
        LibraryScanCache? scanCache,
        int chapterId,
        int mangaId,
        string relativePath,
        string fileName
    ) =>
        MutationEpochCoordinator.UpdateActiveEpochRowPathForChapter(
            library,
            scanCache,
            chapterId,
            mangaId,
            relativePath,
            fileName
        );

    private Task PublishChapterOriginalIndexUpdateAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int chapterId,
        int mangaId,
        string? relativePath,
        string? fileName,
        CancellationToken cancellationToken
    ) =>
        MutationEpochCoordinator.PublishChapterOriginalIndexUpdateAsync(
            context,
            library,
            scanCache,
            chapterId,
            mangaId,
            relativePath,
            fileName,
            cancellationToken
        );

    private Task<bool> CommitPendingMissingChaptersAsync(
        Library library,
        LibraryScanCache scanCache,
        CancellationToken ct
    ) => MutationEpochCoordinator.CommitPendingMissingChaptersAsync(library, scanCache, ct);

    internal static List<string> GetDistinctConfiguredLibraryRoots(Library library)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        void Add(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            string key = PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized)
                ? normalized
                : root;
            if (seen.Add(key))
            {
                roots.Add(root);
            }
        }

        Add(library.NotUpscaledLibraryPath);
        Add(library.UpscaledLibraryPath);
        return roots;
    }

    internal static IEnumerable<string> EnumerateMangaTitles(Manga manga)
    {
        if (!string.IsNullOrEmpty(manga.PrimaryTitle))
        {
            yield return manga.PrimaryTitle;
        }

        if (manga.OtherTitles != null)
        {
            foreach (var alternative in manga.OtherTitles)
            {
                if (!string.IsNullOrEmpty(alternative.Title))
                {
                    yield return alternative.Title;
                }
            }
        }
    }

    private void CleanupEmptyDirectoriesForSource(
        Library library,
        string sourcePath,
        ILogger logger
    )
    {
        string? root = null;
        if (
            !string.IsNullOrEmpty(library.UpscaledLibraryPath)
            && ArchiveFileSafety.IsSameOrUnderDirectory(sourcePath, library.UpscaledLibraryPath)
        )
        {
            root = library.UpscaledLibraryPath;
        }
        else if (
            ArchiveFileSafety.IsSameOrUnderDirectory(sourcePath, library.NotUpscaledLibraryPath)
        )
        {
            root = library.NotUpscaledLibraryPath;
        }

        if (root != null)
        {
            LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(sourcePath, root, logger);
        }
    }

    private void CleanupEmptyDirectoriesAfterGuardedMutation(
        Library library,
        string sourcePath,
        string? libraryRoot
    )
    {
        _testSeams.InvokeBeforeGuardedEmptyDirectoryCleanup(sourcePath);
        if (!string.IsNullOrEmpty(libraryRoot))
        {
            LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                sourcePath,
                libraryRoot,
                logger
            );
            return;
        }

        CleanupEmptyDirectoriesForSource(library, sourcePath, logger);
    }

    private enum IntegrityCheckResult
    {
        Ok,
        Missing,
        Invalid,
        Corrected,
        MaybeInProgress,
    }
}
