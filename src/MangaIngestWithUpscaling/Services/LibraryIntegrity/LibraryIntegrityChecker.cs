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
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Typed test-only hooks for the integrity checker. Null in production; tests install them to
/// inject deterministic filesystem/concurrency changes at named points of the missing-chapter
/// commit protocol.
/// </summary>
internal sealed class LibraryIntegrityCheckerTestHooks
{
    /// <summary>Invoked at the start of the missing-chapter commit, before fresh validation.</summary>
    public Action? BeforeMissingCommitValidation { get; set; }

    /// <summary>
    /// Invoked after the fresh root filename maps validate and before the root mutation policy is
    /// revalidated and any row is removed.
    /// </summary>
    public Action? AfterMissingCommitFilenameMapValidation { get; set; }

    /// <summary>
    /// Invoked per missing-chapter intent inside the commit loop after the pre-loop root policy
    /// check and row load, immediately before the per-row root mutation policy recheck and row
    /// removal. Receives the chapter id of the row about to be removed.
    /// </summary>
    public Action<int>? BeforeMissingChapterRowRemoval { get; set; }

    /// <summary>
    /// Invoked after a same-root archive move has prepared its target directory and immediately
    /// before the mutation boundary validates the move, so tests can inject a deterministic
    /// boundary refusal/state change at that point.
    /// </summary>
    public Action? BeforeMoveBoundaryValidation { get; set; }

    /// <summary>
    /// Invoked immediately before an empty-directory cleanup performed for a guarded mutation,
    /// while the same mutation batch still holds the library gate.
    /// </summary>
    public Action<string>? BeforeGuardedEmptyDirectoryCleanup { get; set; }
}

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
    IStringLocalizer<LibraryIntegrityChecker> localizer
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
    /// Typed test-only hooks for deterministic missing-commit concurrency/fault injection. Null in
    /// production; no production path depends on a test hook being installed.
    /// </summary>
    internal LibraryIntegrityCheckerTestHooks? TestHooks { get; set; }

    private readonly IntegrityCounters _counters = new();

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

    internal sealed class IntegrityCounters
    {
        private int _epochCreate;
        private long _epochIndexLoad;
        private long _epochFilenameMapBuild;
        private long _ownershipSnapshotBuild;
        private long _movedOriginalConflictRowEvaluations;
        private long _orphanSnapshotFullReload;
        private long _orphanSnapshotRowsLoaded;
        private long _orphanSnapshotTargetedRefresh;
        private readonly ConcurrentDictionary<string, int> _filenameMapBuildsByRoot = new(
            StringComparer.Ordinal
        );

        public void IncrementEpochCreate() => Interlocked.Increment(ref _epochCreate);

        public void IncrementEpochIndexLoad() => Interlocked.Increment(ref _epochIndexLoad);

        public void IncrementEpochFilenameMapBuild() =>
            Interlocked.Increment(ref _epochFilenameMapBuild);

        public void IncrementFilenameMapBuild(string root)
        {
            string key = NormalizeCounterRoot(root);
            _filenameMapBuildsByRoot.AddOrUpdate(key, 1, static (_, count) => count + 1);
        }

        public int GetFilenameMapBuildCount(string root) =>
            _filenameMapBuildsByRoot.TryGetValue(NormalizeCounterRoot(root), out int count)
                ? count
                : 0;

        public IReadOnlyDictionary<string, int> ReadFilenameMapBuildCounts() =>
            new Dictionary<string, int>(_filenameMapBuildsByRoot, StringComparer.Ordinal);

        private static string NormalizeCounterRoot(string root)
        {
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            }
            catch
            {
                return root;
            }
        }

        public void IncrementOwnershipSnapshotBuild() =>
            Interlocked.Increment(ref _ownershipSnapshotBuild);

        public void IncrementMovedOriginalConflictRowEvaluation() =>
            Interlocked.Increment(ref _movedOriginalConflictRowEvaluations);

        public void IncrementOrphanSnapshotFullReload() =>
            Interlocked.Increment(ref _orphanSnapshotFullReload);

        public void AddOrphanSnapshotRowsLoaded(int count)
        {
            if (count > 0)
            {
                Interlocked.Add(ref _orphanSnapshotRowsLoaded, count);
            }
        }

        public void IncrementOrphanSnapshotTargetedRefresh() =>
            Interlocked.Increment(ref _orphanSnapshotTargetedRefresh);

        public int ReadEpochCreate() => Volatile.Read(ref _epochCreate);

        public long ReadEpochIndexLoad() => Interlocked.Read(ref _epochIndexLoad);

        public long ReadEpochFilenameMapBuild() => Interlocked.Read(ref _epochFilenameMapBuild);

        public long ReadOwnershipSnapshotBuild() => Interlocked.Read(ref _ownershipSnapshotBuild);

        public long ReadMovedOriginalConflictRowEvaluations() =>
            Interlocked.Read(ref _movedOriginalConflictRowEvaluations);

        public long ReadOrphanSnapshotFullReload() =>
            Interlocked.Read(ref _orphanSnapshotFullReload);

        public long ReadOrphanSnapshotRowsLoaded() =>
            Interlocked.Read(ref _orphanSnapshotRowsLoaded);

        public long ReadOrphanSnapshotTargetedRefresh() =>
            Interlocked.Read(ref _orphanSnapshotTargetedRefresh);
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
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        await using var scanCache = new LibraryScanCache { Counters = _counters };
        SurfacePreservedSafetyArtifactsInLibraryRoots(library, "library scan", ct, scanCache);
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

            return false;
        }

        // Parallelize per-chapter within the library using fresh DbContexts per task
        // Compute totals via DB to avoid relying on loaded graphs
        int totalChaptersInLibrary = await dbContext
            .Chapters.Where(c => c.Manga!.Library!.Id == library.Id)
            .CountAsync(ct);
        int currentInLibrary = 0;
        progress.Report(
            new IntegrityProgress(
                totalChaptersInLibrary,
                currentInLibrary,
                "library",
                $"Checking {library.Name}"
            )
        );

        List<int> chapterIds = await dbContext
            .Chapters.AsNoTracking()
            .Where(c => c.Manga!.Library!.Id == library.Id)
            .Select(c => c.Id)
            .ToListAsync(ct);
        int anyChange = 0;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _maxDegreeOfParallelism,
            CancellationToken = ct,
        };

        await Parallel.ForEachAsync(chapterIds, parallelOptions, async (chapterId, token) =>
        {
            bool changed = await ProcessChapterByIdAsync(chapterId, token, scanCache);
            if (changed)
            {
                Interlocked.Exchange(ref anyChange, 1);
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
        });

        // Commit deferred missing-chapter removals after all chapters were observed, before the
        // orphan scan, so the commit validates a fresh library-wide view under one epoch/gate.
        if (await CommitPendingMissingChaptersAsync(library, scanCache, ct))
        {
            Interlocked.Exchange(ref anyChange, 1);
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
        await using var scanCache = new LibraryScanCache { Counters = _counters };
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
        int anyChange = 0;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _maxDegreeOfParallelism,
            CancellationToken = ct,
        };

        await Parallel.ForEachAsync(chapterIds, parallelOptions, async (chapterId, token) =>
        {
            bool changed = await ProcessChapterByIdAsync(chapterId, token, scanCache);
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

    /// <inheritdoc/>
    public async Task<bool> CheckIntegrity(
        Chapter chapter,
        CancellationToken? cancellationToken = null
    )
    {
        try
        {
            CancellationToken ct = cancellationToken ?? CancellationToken.None;
            await using var scanCache = new LibraryScanCache { Counters = _counters };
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

            var origIntegrity = await CheckOriginalIntegrity(chapter, cancellationToken, scanCache);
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
                    scanCache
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
            return chapterChanged || orphanChanged;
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

    /// <summary>
    /// Surfaces durable <c>.miwu-staged-*</c>, <c>.miwu-backup-*</c> and <c>.miwu-delete-*</c>
    /// safety artifacts preserved in the configured library roots. Read-only: nothing is created,
    /// written, moved, adopted or deleted. Roots that are missing, offline or unreadable are skipped
    /// with a debug log so the scan does not fail or mutate anything.
    /// </summary>
    private void SurfacePreservedSafetyArtifactsInLibraryRoots(
        Library? library,
        string scanScope,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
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
                    cancellationToken
                )
            );
            return;
        }

        SurfacePreservedSafetyArtifactsInLibraryRootsCore(
            library,
            scanScope,
            new HashSet<string>(StringComparer.Ordinal),
            cancellationToken
        );
    }

    private void SurfacePreservedSafetyArtifactsInLibraryRootsCore(
        Library library,
        string scanScope,
        HashSet<string> seen,
        CancellationToken cancellationToken
    )
    {
        SurfacePreservedSafetyArtifactsInRoot(
            library.NotUpscaledLibraryPath,
            "not-upscaled",
            scanScope,
            seen,
            cancellationToken
        );
        SurfacePreservedSafetyArtifactsInRoot(
            library.UpscaledLibraryPath,
            "upscaled",
            scanScope,
            seen,
            cancellationToken
        );
    }

    private void SurfacePreservedSafetyArtifactsInRoot(
        string? root,
        string rootKind,
        string scanScope,
        HashSet<string> seen,
        CancellationToken cancellationToken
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

            foreach (
                string file in Directory.EnumerateFiles(
                    root,
                    TempSiblingPath.SafetyTempPrefix + "*",
                    SearchOption.AllDirectories
                )
            )
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                string name = Path.GetFileName(file);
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
                else if (TempSiblingPath.IsRootAliasProbeName(name))
                {
                    // Root alias probe markers hold no recovery bytes and are reclaimed by the
                    // mutation-time stale probe sweep; never warn or mutate them during a scan.
                    continue;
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

    internal sealed class CachedOriginalArchiveIndex
    {
        private const int MaxReloadAttempts = 3;
        private readonly object _sync = new();
        private readonly SemaphoreSlim _reloadGate = new(1, 1);
        private OriginalArchiveIndex? _index;
        private long _generation;

        private static bool IsFreshCachedIndex(OriginalArchiveIndex? index) =>
            index is not null
            && index.IsComplete
            && !index.IsStale
            && index.GetMutationStaleReason() is null;

        public async Task<OriginalArchiveIndex> GetAsync(
            Func<CancellationToken, Task<OriginalArchiveIndex>> load,
            CancellationToken cancellationToken
        )
        {
            for (int attempt = 0; ; attempt++)
            {
                long observedGeneration;
                OriginalArchiveIndex? current;
                lock (_sync)
                {
                    current = _index;
                    if (IsFreshCachedIndex(current))
                    {
                        return current!;
                    }

                    observedGeneration = _generation;
                }

                await _reloadGate.WaitAsync(cancellationToken);
                try
                {
                    lock (_sync)
                    {
                        current = _index;
                        if (IsFreshCachedIndex(current))
                        {
                            return current!;
                        }

                        observedGeneration = _generation;
                    }

                    OriginalArchiveIndex loaded;
                    try
                    {
                        loaded = await load(cancellationToken);
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        loaded = OriginalArchiveIndex.FromEntries(
                            [],
                            isComplete: false,
                            failureReason: $"could not reload the original archive index: {ex.Message}"
                        );
                    }

                    lock (_sync)
                    {
                        if (_generation == observedGeneration)
                        {
                            _index = loaded;
                            return loaded;
                        }
                    }

                    // An invalidation happened while this load was in flight: the loaded graph may
                    // predate a newly moved/created original, so never publish or return it fresh.
                    loaded.Invalidate();
                    if (attempt + 1 >= MaxReloadAttempts)
                    {
                        // Constant invalidation: return a stale-marked index so every evaluation
                        // fails closed instead of publishing a stale index as fresh.
                        return loaded;
                    }
                }
                finally
                {
                    _reloadGate.Release();
                }
            }
        }

        public void Invalidate()
        {
            lock (_sync)
            {
                _generation++;
                _index?.Invalidate();
            }
        }

        /// <summary>
        /// Re-captures the current mutation version baseline on a still-current complete cached
        /// index after the checker's own successful held-gate batch published its version bump.
        /// Stale/incomplete snapshots are left untouched so the next load reloads fresh.
        /// </summary>
        internal void RefreshBaselineIfCurrent(IEnumerable<string?> libraryRoots)
        {
            lock (_sync)
            {
                OriginalArchiveIndex? current = _index;
                if (current is null || current.IsStale || !current.IsComplete)
                {
                    return;
                }

                current.RefreshMutationVersionBaseline(libraryRoots);
            }
        }

        internal bool TryPublishDelta(
            OriginalArchiveIndex expectedBase,
            int chapterId,
            IReadOnlyList<string> newPaths
        )
        {
            lock (_sync)
            {
                if (
                    !ReferenceEquals(_index, expectedBase)
                    || !expectedBase.IsComplete
                    || expectedBase.IsStale
                )
                {
                    return false;
                }

                OriginalArchiveIndex? newIndex = expectedBase.TryReplaceChapterEntries(
                    chapterId,
                    newPaths
                );
                if (newIndex is null)
                {
                    _generation++;
                    _index?.Invalidate();
                    return false;
                }

                _generation++;
                expectedBase.Invalidate();
                _index = newIndex;
                return true;
            }
        }
    }

    private static void InvalidateSharedOriginalIndex(
        Library? library,
        LibraryScanCache? scanCache,
        OriginalArchiveIndex? index = null
    )
    {
        index?.Invalidate();
        if (
            library is not null
            && library.Id != 0
            && scanCache is not null
            && scanCache.OriginalIndexes.TryGetValue(
                library.Id,
                out CachedOriginalArchiveIndex? cached
            )
        )
        {
            cached.Invalidate();
        }
    }

    internal sealed class ActiveMutationBatch
    {
        public required int LibraryId { get; init; }
        public required LibraryScanCache.LibraryMutationCommitEpoch Epoch { get; init; }
        public required LibraryMutationBatch Batch { get; init; }
        public required bool TransientEpoch { get; init; }
        public ActiveMutationBatch? Parent { get; set; }
        public int Depth { get; set; }
        public bool Released { get; set; }
    }

    /// <summary>
    /// Ambient per-logical-operation stack of held mutation batches. Nested guarded calls in the
    /// same logical operation reuse the already-held batch (the library gate is not reentrant);
    /// sibling parallel chapter workers start with no batch and each acquire their own only around
    /// an actual mutation.
    /// </summary>
    private readonly AsyncLocal<ActiveMutationBatch?> _activeMutationBatches = new();

    /// <summary>
    /// Activates the batch lease returned by <see cref="EnsureMutationEpochAsync" /> in the
    /// caller's async context. AsyncLocal values set inside an async helper do not flow back to the
    /// awaiting caller, so the caller must publish the lease in its own context before making
    /// nested guarded calls or disposing it.
    /// </summary>
    private void ActivateMutationBatchContext(LibraryScanCache.LibraryMutationCommitEpoch? epoch)
    {
        if (epoch is null)
        {
            return;
        }

        ActiveMutationBatch? state = epoch.ActiveBatchScope;
        if (
            state is not null
            && !state.Released
            && ReferenceEquals(state.Epoch, epoch)
            && !ReferenceEquals(_activeMutationBatches.Value, state)
        )
        {
            _activeMutationBatches.Value = state;
        }
    }

    private ActiveMutationBatch? FindActiveMutationBatch(int libraryId)
    {
        ActiveMutationBatch? state = _activeMutationBatches.Value;
        while (state is not null)
        {
            if (!state.Released && state.LibraryId == libraryId)
            {
                return state;
            }

            state = state.Parent;
        }

        return null;
    }

    private ActiveMutationBatch? FindActiveStateForEpoch(
        LibraryScanCache.LibraryMutationCommitEpoch epoch
    )
    {
        ActiveMutationBatch? state = _activeMutationBatches.Value;
        while (state is not null)
        {
            if (!state.Released && ReferenceEquals(state.Epoch, epoch))
            {
                return state;
            }

            state = state.Parent;
        }

        return null;
    }

    private void RemoveActiveState(ActiveMutationBatch target)
    {
        ActiveMutationBatch? previous = null;
        ActiveMutationBatch? current = _activeMutationBatches.Value;
        while (current is not null)
        {
            if (ReferenceEquals(current, target))
            {
                if (previous is null)
                {
                    _activeMutationBatches.Value = current.Parent;
                }
                else
                {
                    previous.Parent = current.Parent;
                }

                return;
            }

            previous = current;
            current = current.Parent;
        }
    }

    /// <summary>
    /// Acquires a library mutation batch lease for one guarded mutation operation and returns the
    /// cached epoch snapshot verified/refreshed under that held gate. The gate is NOT held between
    /// operations: every call acquires it, checks the epoch snapshot is still current (versions,
    /// stale/complete state), reloads fresh when another writer mutated the library, and returns a
    /// lease that publishes the version bump and releases the gate when disposed. Nested calls in
    /// the same logical operation share the held batch instead of re-acquiring the non-reentrant
    /// library gate. Callers release via <see cref="DisposeTransientEpochAsync" /> (the shared
    /// finally seam) which finalizes the outermost lease.
    /// </summary>
    private async Task<(
        OriginalArchiveIndex? Index,
        LibraryScanCache.LibraryMutationCommitEpoch? Epoch
    )> EnsureMutationEpochAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        CancellationToken ct
    )
    {
        ActiveMutationBatch? existing = FindActiveMutationBatch(library.Id);
        if (existing is not null)
        {
            // Reusing the active batch must only happen for a usable epoch snapshot. A poisoned or
            // otherwise unavailable nested epoch refuses without taking an extra depth reference,
            // so the outer operation's finally seam still finalizes and releases the one held batch.
            OriginalArchiveIndex? existingIndex = existing.Epoch.CurrentIndex;
            if (existingIndex is null)
            {
                return (null, null);
            }

            existing.Depth++;
            return (existingIndex, existing.Epoch);
        }

        LibraryMutationBatch batch;
        try
        {
            batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath],
                ct
            );
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, null);
        }

        try
        {
            (
                OriginalArchiveIndex? index,
                LibraryScanCache.LibraryMutationCommitEpoch? epoch
            ) epochResult;
            if (scanCache is not null)
            {
                epochResult = await scanCache.AcquireEpochUnderHeldBatchAsync(
                    context,
                    library,
                    _counters,
                    ct
                );
            }
            else
            {
                (
                    LibraryScanCache.LibraryMutationCommitEpoch? transientEpoch,
                    OriginalArchiveIndex? transientIndex,
                    _
                ) = await LibraryScanCache.LibraryMutationCommitEpoch.CreateUnderHeldBatchAsync(
                    cache: null,
                    context,
                    library,
                    _counters,
                    ct
                );
                epochResult = (transientIndex, transientEpoch);
            }

            if (epochResult.index is null || epochResult.epoch is null)
            {
                await batch.DisposeAsync();
                return (null, null);
            }

            var state = new ActiveMutationBatch
            {
                LibraryId = library.Id,
                Epoch = epochResult.epoch,
                Batch = batch,
                TransientEpoch = scanCache is null,
                Parent = _activeMutationBatches.Value,
                Depth = 1,
            };
            epochResult.epoch.AttachBatch(batch);
            epochResult.epoch.ActiveBatchScope = state;
            return (epochResult.index, epochResult.epoch);
        }
        catch
        {
            await batch.DisposeAsync();
            throw;
        }
    }

    private async Task DisposeTransientEpochAsync(
        LibraryScanCache.LibraryMutationCommitEpoch? epoch
    )
    {
        if (epoch is null)
        {
            return;
        }

        ActiveMutationBatch? state = FindActiveStateForEpoch(epoch) ?? epoch.ActiveBatchScope;
        if (state is null)
        {
            if (epoch.IsTransient)
            {
                await epoch.DisposeAsync();
            }

            return;
        }

        state.Depth--;
        if (state.Depth > 0)
        {
            return;
        }

        state.Released = true;
        RemoveActiveState(state);

        LibraryScanCache.LibraryMutationCommitEpoch epochToFinalize = state.Epoch;
        LibraryMutationBatch batch = state.Batch;
        if (ReferenceEquals(epochToFinalize.ActiveBatchScope, state))
        {
            epochToFinalize.ActiveBatchScope = null;
        }
        try
        {
            if (batch.MutationStarted)
            {
                try
                {
                    epochToFinalize.PublishBatchMutationVersionAndRefreshBaseline(batch);
                }
                catch
                {
                    epochToFinalize.Poison();
                }
            }
        }
        finally
        {
            epochToFinalize.DetachBatch(batch);
            if (state.TransientEpoch)
            {
                epochToFinalize.Dispose();
            }

            await batch.DisposeAsync();
        }
    }

    private async Task<OriginalArchiveIndex> GetOriginalArchiveIndexAsync(
        ApplicationDbContext context,
        Library library,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache
    )
    {
        if (scanCache is null || library.Id == 0)
        {
            return await OriginalArchiveIndex.LoadForLibraryAsync(
                context,
                library,
                cancellationToken
            );
        }

        CachedOriginalArchiveIndex cached = scanCache.OriginalIndexes.GetOrAdd(
            library.Id,
            static _ => new CachedOriginalArchiveIndex()
        );
        return await cached.GetAsync(
            async token =>
            {
                List<Manga> libraryMangas = await scanCache.GetLibraryGraphAsync(
                    context,
                    library,
                    token
                );
                return await OriginalArchiveIndex.LoadForLibraryAsync(
                    context,
                    library,
                    libraryMangas,
                    token
                );
            },
            cancellationToken
        );
    }

    private const int MaxOriginalIndexRefreshAttempts = 4;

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
        string? expectedTitle = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        LibraryScanCache cache = scanCache ?? new LibraryScanCache { Counters = _counters };
        HashSet<string> titles = await cache.GetOwnedSeriesTitlesBaseAsync(
            context,
            manga,
            logger,
            cancellationToken
        );
        if (!string.IsNullOrWhiteSpace(expectedTitle))
        {
            titles.Add(expectedTitle);
        }

        return titles;
    }

    private async Task PublishChapterOriginalIndexUpdateAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int chapterId,
        int mangaId,
        string? relativePath,
        string? fileName,
        CancellationToken cancellationToken
    )
    {
        if (scanCache is null || library.Id == 0)
        {
            InvalidateSharedOriginalIndex(library, scanCache);
            return;
        }

        LibraryScanCache.LibraryMutationCommitEpoch? activeEpoch = scanCache.GetActiveMutationEpoch(
            library.Id
        );
        const int maxCachedDeltaPublishAttempts = 3;
        IReadOnlyList<string>? resolvedPaths = null;
        OriginalArchiveIndex? lastIndex = null;
        bool cachedPublished = false;
        for (int attempt = 0; attempt < maxCachedDeltaPublishAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OriginalArchiveIndex index = await GetOriginalArchiveIndexAsync(
                context,
                library,
                cancellationToken,
                scanCache
            );
            lastIndex = index;
            if (
                !IsUsableOriginalIndex(index)
                || !index.TryBuildChapterEntryPaths(
                    mangaId,
                    relativePath,
                    fileName,
                    out IReadOnlyList<string> paths
                )
            )
            {
                break;
            }

            resolvedPaths ??= paths;
            if (
                scanCache.OriginalIndexes.TryGetValue(
                    library.Id,
                    out CachedOriginalArchiveIndex? cached
                ) && cached.TryPublishDelta(index, chapterId, paths)
            )
            {
                cachedPublished = true;
                break;
            }
        }

        if (!cachedPublished)
        {
            // Only a cached-index delta that still cannot be published after bounded retries
            // invalidates the cached index. A concurrent reference race is expected and must not
            // poison the independently updated mutation epoch.
            InvalidateSharedOriginalIndex(library, scanCache, lastIndex);
        }

        // Update the active epoch snapshot independently of the cached-index publish outcome so a
        // concurrent cached-delta race never poisons a healthy epoch. Only an unavailable epoch
        // snapshot or a delta the epoch itself cannot apply poisons it (fail closed).
        if (activeEpoch is not null)
        {
            ActiveMutationBatch? activeBatch = FindActiveMutationBatch(library.Id);
            if (activeBatch is null || !ReferenceEquals(activeBatch.Epoch, activeEpoch))
            {
                // Never mutate a cached epoch snapshot outside a held mutation batch.
                activeEpoch.Poison();
                return;
            }

            OriginalArchiveIndex? epochIndex = activeEpoch.CurrentIndex;
            if (epochIndex is null)
            {
                activeEpoch.Poison();
            }
            else
            {
                bool epochUpdated;
                if (
                    epochIndex.TryBuildChapterEntryPaths(
                        mangaId,
                        relativePath,
                        fileName,
                        out IReadOnlyList<string> epochPaths
                    )
                )
                {
                    epochUpdated = activeEpoch.TryReplaceChapterEntries(chapterId, epochPaths);
                }
                else if (resolvedPaths is not null)
                {
                    epochUpdated = activeEpoch.TryReplaceChapterEntries(chapterId, resolvedPaths);
                }
                else
                {
                    epochUpdated = false;
                }

                if (!epochUpdated)
                {
                    activeEpoch.Poison();
                }
                else
                {
                    activeEpoch.TrySetRowMangaId(chapterId, mangaId);
                    activeEpoch.MarkSharedIndexSynchronized();
                }
            }
        }
    }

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
    private static bool IsUsableOriginalIndex(OriginalArchiveIndex index) =>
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
    )
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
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
        string operation
    )
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            logger.LogWarning(
                "Preserving archive during {Operation}: the candidate original path is empty or unavailable.",
                operation
            );
            return false;
        }

        ArchiveDecision ownDecision = index.Evaluate(
            candidatePath,
            ownerChapterId,
            operationTargetsOwnOriginal: true,
            logger
        );
        if (ownDecision.Action == ArchiveMutationDecision.Proceed)
        {
            return true;
        }

        ArchiveDecision distinctDecision = index.Evaluate(
            candidatePath,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (distinctDecision.Action == ArchiveMutationDecision.Proceed)
        {
            return true;
        }

        logger.LogWarning(
            "Preserving archive '{CandidatePath}' during {Operation}: candidate could not be proven safe ({OwnReason}; {DistinctReason}).",
            candidatePath,
            operation,
            ownDecision.Reason,
            distinctDecision.Reason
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

    private void UpdateActiveEpochRowPathForChapter(
        Library library,
        LibraryScanCache? scanCache,
        int chapterId,
        int mangaId,
        string relativePath,
        string fileName
    )
    {
        if (scanCache is null)
        {
            return;
        }

        LibraryScanCache.LibraryMutationCommitEpoch? epoch = scanCache.GetActiveMutationEpoch(
            library.Id
        );
        if (epoch is null)
        {
            return;
        }

        ActiveMutationBatch? activeBatch = FindActiveMutationBatch(library.Id);
        if (activeBatch is null || !ReferenceEquals(activeBatch.Epoch, epoch))
        {
            // Never update a cached epoch snapshot outside a held mutation batch.
            epoch.Poison();
            return;
        }

        OriginalArchiveIndex? epochIndex = epoch.CurrentIndex;
        if (epochIndex is null)
        {
            return;
        }

        if (
            epochIndex.TryBuildChapterEntryPaths(
                mangaId,
                relativePath,
                fileName,
                out IReadOnlyList<string> paths
            )
        )
        {
            epoch.TryReplaceChapterEntries(chapterId, paths);
            epoch.TrySetRowMangaId(chapterId, mangaId);
            return;
        }

        if (
            !string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
            && !string.IsNullOrWhiteSpace(relativePath)
        )
        {
            try
            {
                epoch.TryReplaceChapterEntries(
                    chapterId,
                    [Path.Combine(library.NotUpscaledLibraryPath, relativePath)]
                );
                epoch.TrySetRowMangaId(chapterId, mangaId);
            }
            catch
            {
                // Mapping update is best effort; a failed delta poisons the epoch fail-closed.
            }
        }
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
    /// Guarded duplicate deletion under the alias-aware chapter write gate: the root mutation
    /// policy and both archive paths are evaluated (own-original vs distinct semantics per path)
    /// before and inside the gate, then the byte-identical duplicate protocol runs without
    /// overwriting the preserved target.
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
                "Refusing {Operation} of '{SourcePath}': a fresh complete original archive index under the library mutation gate is unavailable. Preserving both archives.",
                operation,
                sourcePath
            );
            scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
            return false;
        }

        ActivateMutationBatchContext(epoch);
        try
        {
            bool EvaluateBoth(OriginalArchiveIndex currentIndex)
            {
                bool sourceOk = sourceTargetsOwnOriginal
                    ? EvaluateOwnOriginalCandidateGuard(
                        currentIndex,
                        sourcePath,
                        ownerChapterId,
                        operation
                    )
                    : EvaluateOriginalGuard(
                        currentIndex,
                        sourcePath,
                        ownerChapterId,
                        operationTargetsOwnOriginal: false,
                        operation
                    );
                if (!sourceOk)
                {
                    return false;
                }

                return preservedTargetTargetsOwnOriginal
                    ? EvaluateOriginalGuard(
                        currentIndex,
                        preservedTargetPath,
                        ownerChapterId,
                        operationTargetsOwnOriginal: true,
                        operation
                    )
                    : EvaluateOriginalGuard(
                        currentIndex,
                        preservedTargetPath,
                        ownerChapterId,
                        operationTargetsOwnOriginal: false,
                        operation
                    );
            }

            if (!EvaluateBoth(epochIndex))
            {
                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                return false;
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
            if (currentIndex is null || !EvaluateBoth(currentIndex))
            {
                epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                return false;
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
                return false;
            }

            string? duplicateLibraryRoot = ResolveDuplicateDeleteLibraryRoot(
                library,
                sourcePath,
                preservedTargetPath
            );
            if (duplicateLibraryRoot is null)
            {
                logger.LogWarning(
                    "Refusing {Operation} of '{SourcePath}': no configured library root strictly contains both the duplicate source and preserved target in their normalized lexical and symlink-resolved physical paths.",
                    operation,
                    sourcePath
                );
                scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
                epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
                return false;
            }

            ArchiveMutationProtectionMode sourceProtection = sourceTargetsOwnOriginal
                ? ArchiveMutationProtectionMode.OwnOriginalOrDistinct
                : ArchiveMutationProtectionMode.Distinct;
            ArchiveMutationProtectionMode targetProtection = preservedTargetTargetsOwnOriginal
                ? ArchiveMutationProtectionMode.OwnOriginal
                : ArchiveMutationProtectionMode.Distinct;

            bool deleted = ArchiveFileSafety.TryDeleteDuplicateFile(
                sourcePath,
                preservedTargetPath,
                logger,
                duplicateLibraryRoot,
                epoch.Batch,
                currentIndex,
                ownerChapterId: ownerChapterId,
                sourceProtection: sourceProtection,
                preservedTargetProtection: targetProtection,
                invalidateProtectedOriginalsOnDelete: false
            );
            MarkSafetyArtifactsDirty(library, scanCache);
            if (deleted)
            {
                scanCache?.ApplySuccessfulFileDelete(sourcePath);
                epoch.ApplyFileDelete(sourcePath);
                if (sourceTargetsOwnOriginal)
                {
                    if (!epoch.TryRemoveChapterPathIfIndexed(ownerChapterId, sourcePath))
                    {
                        epoch.Poison();
                    }
                }

                InvalidateSharedOriginalIndex(library, scanCache);
                CleanupEmptyDirectoriesAfterGuardedMutation(library, sourcePath, libraryRoot: null);
                return true;
            }

            if (!File.Exists(sourcePath))
            {
                // The delete failed but the source is now absent: file state is ambiguous.
                epoch.Poison();
                InvalidateSharedOriginalIndex(library, scanCache);
            }
            else
            {
                epoch.InvalidateFilenameMapsForPaths(sourcePath, preservedTargetPath);
            }

            scanCache?.InvalidateFilenameIndexesForPaths(sourcePath, preservedTargetPath);
            return false;
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }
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
                    operation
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
                TestHooks?.BeforeMoveBoundaryValidation?.Invoke();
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
                cancellationToken
            );
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }
    }

    private async Task<bool> DeleteArchiveWithEpochAsync(
        string path,
        string libraryRoot,
        Library library,
        LibraryScanCache? scanCache,
        LibraryScanCache.LibraryMutationCommitEpoch epoch,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        string operation,
        CancellationToken cancellationToken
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
                "Preserving archive during {Operation}: {Reason}.",
                operation,
                movedConflict
            );
            return false;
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
            byte[] header = new byte[32];
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string currentExtension = Path.GetExtension(entry.FullName);
                if (!ImageConstants.IsSupportedImageExtension(currentExtension))
                {
                    continue;
                }

                int read = 0;
                using Stream entryStream = entry.Open();
                while (read < header.Length)
                {
                    int chunk = entryStream.Read(header, read, header.Length - read);
                    if (chunk <= 0)
                    {
                        break;
                    }

                    read += chunk;
                }

                if (
                    ImageConstants.DetectImageFormatFromHeader(header.AsSpan(0, read))
                    is ImageFormat detected
                )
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
                context,
                taskQueue,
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

    private async Task<bool> ReconcileOrphansForChapterMangaAsync(
        Chapter chapter,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    )
    {
        int mangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
        if (mangaId == 0)
        {
            return false;
        }

        try
        {
            Manga? manga = await dbContext
                .MangaSeries.AsNoTracking()
                .Include(m => m.Library)
                .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
            if (manga?.Library == null)
            {
                return false;
            }

            int chapterCount = await dbContext.Chapters.CountAsync(
                c => c.MangaId == mangaId,
                cancellationToken
            );
            return await CheckForOrphanedFiles(
                manga.Library,
                new Progress<IntegrityProgress>(_ => { }),
                chapterCount,
                cancellationToken,
                targetManga: manga,
                scanCache: scanCache
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not reconcile orphaned files for manga {MangaId}.",
                mangaId
            );
            return false;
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

    internal sealed record MissingChapterIntent(
        int ChapterId,
        int MangaId,
        string RelativePath,
        string FileName,
        bool IsUpscaled
    );

    private sealed record ChapterPathRow(
        int Id,
        int MangaId,
        string? RelativePath,
        string? FileName
    );

    internal sealed record ResolvedLibraryRoots(
        string ResolvedNotUpscaledRoot,
        string? ResolvedUpscaledRoot,
        bool NotUpscaledRootSameOrUnderUpscaledRoot,
        bool UpscaledRootSameOrUnderNotUpscaledRoot
    );

    internal sealed record RootFilenameCandidateSnapshot(
        IReadOnlyList<string> Paths,
        bool Complete,
        Exception? Error,
        long Sequence
    );

    /// <summary>
    /// Per-top-level-scan memo of the library-wide original archive index, so each chapter in a
    /// parallel scan reuses one load instead of reloading every manga and chapter of the library.
    /// The index object is invalidated after every mutation that changes original ownership or rows;
    /// the next access reloads it through the calling worker's own DbContext.
    /// </summary>
    internal sealed class LibraryScanCache
    {
        public ConcurrentDictionary<int, CachedOriginalArchiveIndex> OriginalIndexes { get; } =
            new();

        private readonly ConcurrentDictionary<int, LibraryGraphEntry> _libraryGraphs = new();
        private readonly ConcurrentDictionary<int, OwnedSeriesTitlesEntry> _ownedSeriesTitles =
            new();
        private readonly ConcurrentDictionary<RootGuardKey, RootGuardEntry> _rootGuards = new();
        private readonly ConcurrentDictionary<
            SafetyArtifactRootKey,
            SafetyArtifactState
        > _safetySurfaces = new();
        private readonly ConcurrentDictionary<LibraryRootKey, ResolvedLibraryRoots> _resolvedRoots =
            new();
        private readonly ConcurrentDictionary<string, RootFilenameEntry> _rootFilenameIndexes = new(
            StringComparer.Ordinal
        );
        private readonly ConcurrentDictionary<int, MutationEpochEntry> _mutationEpochs = new();
        private readonly ConcurrentDictionary<
            int,
            CandidateOwnershipSnapshotEntry
        > _candidateOwnershipSnapshots = new();
        private readonly object _missingSync = new();
        private readonly Dictionary<int, MissingChapterIntent> _missingIntents = new();
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>
        /// Records a deferred missing-chapter removal intent observed during analysis. Deduplicated
        /// by chapter id; thread-safe for parallel chapter scans.
        /// </summary>
        public void RecordMissingChapter(
            int chapterId,
            int mangaId,
            string relativePath,
            string fileName,
            bool isUpscaled
        )
        {
            lock (_missingSync)
            {
                _missingIntents[chapterId] = new MissingChapterIntent(
                    chapterId,
                    mangaId,
                    relativePath,
                    fileName,
                    isUpscaled
                );
            }
        }

        /// <summary>Atomically drains all deferred missing-chapter removal intents.</summary>
        public List<MissingChapterIntent> TakeMissingChapterIntents()
        {
            lock (_missingSync)
            {
                var intents = new List<MissingChapterIntent>(_missingIntents.Values);
                _missingIntents.Clear();
                return intents;
            }
        }

        public void RefreshCachedOriginalIndexBaselineIfCurrent(
            int libraryId,
            IEnumerable<string?> libraryRoots
        )
        {
            if (OriginalIndexes.TryGetValue(libraryId, out CachedOriginalArchiveIndex? cached))
            {
                cached.RefreshBaselineIfCurrent(libraryRoots);
            }
        }

        /// <summary>
        /// Marks every cached original index stale and drops the candidate-ownership title
        /// snapshot cache. Called when a destructive mutation epoch is created so no cached
        /// authorization survives across the epoch boundary.
        /// </summary>
        /// <remarks>
        /// Scan-wide root filename maps are deliberately not invalidated here. Guarded mutations
        /// apply their exact move/delete delta to those maps and failure paths invalidate the
        /// affected paths, so marking every root dirty forced a second recursive root enumeration
        /// whenever a parallel chapter worker searched after the mutation epoch was opened. That
        /// made the per-root build count depend on chapter scheduling; the epoch owns a separate
        /// fresh all-root map for commit-time missing-chapter validation.
        /// </remarks>
        public void InvalidateCachesForMutationEpoch()
        {
            foreach (CachedOriginalArchiveIndex cached in OriginalIndexes.Values)
            {
                cached.Invalidate();
            }

            _candidateOwnershipSnapshots.Clear();
        }

        /// <summary>
        /// Returns the library's candidate-ownership title snapshot, building it at most once per
        /// library per cache lifetime (until invalidated by a mutation epoch). Building it once
        /// makes per-candidate ownership checks O(own titles) instead of O(all series titles).
        /// </summary>
        public async Task<CandidateOwnershipTitleSnapshot> GetCandidateOwnershipTitleSnapshotAsync(
            ApplicationDbContext context,
            Library library,
            IntegrityCounters counters,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (library.Id == 0)
            {
                List<Manga> uncached = await LoadLibraryGraphAsync(
                    context,
                    library,
                    cancellationToken
                );
                counters.IncrementOwnershipSnapshotBuild();
                return BuildCandidateOwnershipTitleSnapshot(uncached);
            }

            CandidateOwnershipSnapshotEntry entry = _candidateOwnershipSnapshots.GetOrAdd(
                library.Id,
                static _ => new CandidateOwnershipSnapshotEntry()
            );
            lock (entry.Sync)
            {
                if (entry.Value is { } cached)
                {
                    return cached;
                }
            }

            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                lock (entry.Sync)
                {
                    if (entry.Value is { } cached)
                    {
                        return cached;
                    }
                }

                List<Manga> mangas = await GetLibraryGraphAsync(
                    context,
                    library,
                    cancellationToken
                );
                CandidateOwnershipTitleSnapshot snapshot = BuildCandidateOwnershipTitleSnapshot(
                    mangas
                );
                counters.IncrementOwnershipSnapshotBuild();
                lock (entry.Sync)
                {
                    entry.Value ??= snapshot;
                    return entry.Value;
                }
            }
            finally
            {
                entry.Gate.Release();
            }
        }

        /// <summary>
        /// Obtains (or reloads) the cached library mutation epoch while the caller already holds the
        /// library mutation gate through a <see cref="LibraryMutationBatch" />. Verifies the cached
        /// snapshot is still current under the gate (stale/complete/version coverage), reloads a
        /// fresh index + row inventory and clears derived maps when another writer advanced the
        /// versions between batches, and fails closed when a complete load cannot be produced.
        /// </summary>
        public async Task<(
            OriginalArchiveIndex? Index,
            LibraryMutationCommitEpoch? Epoch
        )> AcquireEpochUnderHeldBatchAsync(
            ApplicationDbContext context,
            Library library,
            IntegrityCounters counters,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            Counters ??= counters;
            MutationEpochEntry entry = _mutationEpochs.GetOrAdd(
                library.Id,
                static _ => new MutationEpochEntry()
            );
            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                LibraryMutationCommitEpoch? existing;
                lock (entry.Sync)
                {
                    existing = entry.Epoch;
                }

                if (existing is not null)
                {
                    if (existing.IsDisposed)
                    {
                        lock (entry.Sync)
                        {
                            entry.Epoch = null;
                        }

                        existing = null;
                    }
                    else
                    {
                        bool current = await existing.EnsureCurrentUnderHeldBatchAsync(
                            context,
                            cancellationToken
                        );
                        return (current ? existing.CurrentIndex : null, existing);
                    }
                }

                (LibraryMutationCommitEpoch? createdEpoch, OriginalArchiveIndex? createdIndex, _) =
                    await LibraryMutationCommitEpoch.CreateUnderHeldBatchAsync(
                        this,
                        context,
                        library,
                        counters,
                        cancellationToken
                    );
                if (createdEpoch is null || createdIndex is null)
                {
                    return (null, null);
                }

                lock (entry.Sync)
                {
                    entry.Epoch = createdEpoch;
                }

                return (createdIndex, createdEpoch);
            }
            finally
            {
                entry.Gate.Release();
            }
        }

        public LibraryMutationCommitEpoch? GetActiveMutationEpoch(int libraryId)
        {
            if (!_mutationEpochs.TryGetValue(libraryId, out MutationEpochEntry? entry))
            {
                return null;
            }

            lock (entry.Sync)
            {
                return entry.Epoch;
            }
        }

        public void PoisonActiveMutationEpoch(int libraryId)
        {
            GetActiveMutationEpoch(libraryId)?.Poison();
        }

        public void PoisonActiveMutationEpochIfSame(int libraryId, LibraryMutationCommitEpoch epoch)
        {
            if (!_mutationEpochs.TryGetValue(libraryId, out MutationEpochEntry? entry))
            {
                return;
            }

            lock (entry.Sync)
            {
                if (ReferenceEquals(entry.Epoch, epoch))
                {
                    entry.Epoch = null;
                }
            }
        }

        /// <summary>
        /// Disposes and drops every active mutation epoch owned by this cache. Releasing the epoch
        /// releases its library mutation gate and invalidates its snapshot; idempotent.
        /// </summary>
        public async Task ReleaseMutationEpochsAsync()
        {
            var epochs = new List<LibraryMutationCommitEpoch>();
            foreach (KeyValuePair<int, MutationEpochEntry> pair in _mutationEpochs.ToArray())
            {
                lock (pair.Value.Sync)
                {
                    if (pair.Value.Epoch is { } epoch)
                    {
                        pair.Value.Epoch = null;
                        epochs.Add(epoch);
                    }
                }
            }

            foreach (LibraryMutationCommitEpoch epoch in epochs)
            {
                await epoch.DisposeAsync();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ReleaseMutationEpochsAsync().GetAwaiter().GetResult();
            OriginalIndexes.Clear();
            _libraryGraphs.Clear();
            _ownedSeriesTitles.Clear();
            _rootGuards.Clear();
            _safetySurfaces.Clear();
            _resolvedRoots.Clear();
            _rootFilenameIndexes.Clear();
            _candidateOwnershipSnapshots.Clear();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await ReleaseMutationEpochsAsync();
            OriginalIndexes.Clear();
            _libraryGraphs.Clear();
            _ownedSeriesTitles.Clear();
            _rootGuards.Clear();
            _safetySurfaces.Clear();
            _resolvedRoots.Clear();
            _rootFilenameIndexes.Clear();
            _candidateOwnershipSnapshots.Clear();
        }

        internal static CandidateOwnershipTitleSnapshot BuildCandidateOwnershipTitleSnapshot(
            IReadOnlyList<Manga> libraryMangas
        )
        {
            var snapshot = new CandidateOwnershipTitleSnapshot();
            foreach (Manga libraryManga in libraryMangas)
            {
                var owned = new MangaOwnedTitleSet();
                foreach (string title in EnumerateMangaTitles(libraryManga))
                {
                    if (string.IsNullOrEmpty(title))
                    {
                        continue;
                    }

                    owned.SeriesTitles.Add(title);
                    owned.TitleDirectories.Add(PathEscaper.EscapeDirectoryName(title));
                    owned.TitleDirectories.Add(title);
                }

                if (libraryManga.Id != 0 && !snapshot.MangaOwnedTitles.ContainsKey(libraryManga.Id))
                {
                    snapshot.MangaOwnedTitles[libraryManga.Id] = owned;
                }

                foreach (string title in owned.SeriesTitles)
                {
                    snapshot.SeriesTitleMangaCounts.TryGetValue(title, out int titleCount);
                    snapshot.SeriesTitleMangaCounts[title] = titleCount + 1;
                }

                foreach (string directory in owned.TitleDirectories)
                {
                    snapshot.TitleDirectoryMangaCounts.TryGetValue(
                        directory,
                        out int directoryCount
                    );
                    snapshot.TitleDirectoryMangaCounts[directory] = directoryCount + 1;
                }
            }

            return snapshot;
        }

        public async Task<List<Manga>> GetLibraryGraphAsync(
            ApplicationDbContext context,
            Library library,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (library.Id == 0)
            {
                return await LoadLibraryGraphAsync(context, library, cancellationToken);
            }

            LibraryGraphEntry entry = _libraryGraphs.GetOrAdd(library.Id, static _ => new());
            lock (entry.Sync)
            {
                if (entry.Value is { } cached)
                {
                    return cached;
                }
            }

            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                lock (entry.Sync)
                {
                    if (entry.Value is { } cached)
                    {
                        return cached;
                    }
                }

                List<Manga> loaded = await LoadLibraryGraphAsync(
                    context,
                    library,
                    cancellationToken
                );
                lock (entry.Sync)
                {
                    entry.Value ??= loaded;
                    return entry.Value;
                }
            }
            finally
            {
                entry.Gate.Release();
            }
        }

        private static Task<List<Manga>> LoadLibraryGraphAsync(
            ApplicationDbContext context,
            Library library,
            CancellationToken cancellationToken
        ) =>
            context
                .MangaSeries.Include(m => m.OtherTitles)
                .AsNoTracking()
                .Where(m => m.LibraryId == library.Id)
                .ToListAsync(cancellationToken);

        public async Task<HashSet<string>> GetOwnedSeriesTitlesBaseAsync(
            ApplicationDbContext? context,
            Manga manga,
            ILogger logger,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            int mangaId = manga.Id;
            if (context is null || mangaId == 0)
            {
                return CollectLoadedSeriesTitles(manga);
            }

            OwnedSeriesTitlesEntry entry = _ownedSeriesTitles.GetOrAdd(mangaId, static _ => new());
            lock (entry.Sync)
            {
                if (entry.Value is { } cached)
                {
                    HashSet<string> copy = new(cached, StringComparer.Ordinal);
                    AddLoadedSeriesTitles(manga, copy);
                    return copy;
                }
            }

            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                lock (entry.Sync)
                {
                    if (entry.Value is { } cached)
                    {
                        HashSet<string> copy = new(cached, StringComparer.Ordinal);
                        AddLoadedSeriesTitles(manga, copy);
                        return copy;
                    }
                }

                HashSet<string> titles = CollectLoadedSeriesTitles(manga);
                try
                {
                    List<string> storedTitles = await context
                        .MangaAlternativeTitles.Where(t => t.MangaId == mangaId)
                        .Select(t => t.Title)
                        .ToListAsync(cancellationToken);
                    foreach (string title in storedTitles)
                    {
                        if (!string.IsNullOrWhiteSpace(title))
                        {
                            titles.Add(title);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(
                        ex,
                        "Could not load stored alternative titles for manga {MangaId}; using loaded titles.",
                        mangaId
                    );
                    // A failed stored-title query must not poison the scan cache; the next call
                    // retries the database and this caller gets the loaded-title fallback.
                    return titles;
                }

                lock (entry.Sync)
                {
                    entry.Value ??= new HashSet<string>(titles, StringComparer.Ordinal);
                    HashSet<string> copy = new(entry.Value, StringComparer.Ordinal);
                    AddLoadedSeriesTitles(manga, copy);
                    return copy;
                }
            }
            finally
            {
                entry.Gate.Release();
            }
        }

        private static HashSet<string> CollectLoadedSeriesTitles(Manga manga)
        {
            var titles = new HashSet<string>(StringComparer.Ordinal);
            AddLoadedSeriesTitles(manga, titles);
            return titles;
        }

        private static void AddLoadedSeriesTitles(Manga manga, HashSet<string> titles)
        {
            if (!string.IsNullOrWhiteSpace(manga.PrimaryTitle))
            {
                titles.Add(manga.PrimaryTitle);
            }

            foreach (MangaAlternativeTitle alternative in manga.OtherTitles ?? [])
            {
                if (!string.IsNullOrWhiteSpace(alternative.Title))
                {
                    titles.Add(alternative.Title);
                }
            }
        }

        /// <summary>
        /// Returns the mutation-entry root policy decision for <paramref name="library" />.
        /// </summary>
        /// <remarks>
        /// The reversible bind-mount probe (<see cref="ArchiveFileSafety.EvaluateLibraryRootAliasesForMutationAsync" />)
        /// is deliberately performed once per root set per scan: parallel first mutations
        /// single-flight through the per-key gate, and the resulting decision is cached. Every
        /// subsequent mutation still revalidates the configured roots (existence, readability,
        /// same/aliased identity) with the non-mutating scan policy in
        /// <see cref="RevalidateRootMutationDecisionAsync" />. This narrows, but does not
        /// eliminate, the TOCTOU window for a bind-mount alias created after the first probe; that
        /// trade-off is intentional for the scan performance requirement. A failed revalidation
        /// drops the cached proceed so the next attempt probes again.
        /// </remarks>
        public async Task<ArchiveDecision> GetOrEvaluateRootMutationDecisionAsync(
            Library library,
            ILogger logger,
            CancellationToken cancellationToken
        )
        {
            var key = new RootGuardKey(
                library.Id,
                library.NotUpscaledLibraryPath ?? string.Empty,
                library.UpscaledLibraryPath ?? string.Empty
            );
            RootGuardEntry entry = _rootGuards.GetOrAdd(key, static _ => new());
            ArchiveDecision? cached;
            int revision;
            lock (entry.Sync)
            {
                cached = entry.Decision;
                revision = entry.Revision;
            }

            if (cached is { } existingDecision)
            {
                return await RevalidateRootMutationDecisionAsync(
                    entry,
                    existingDecision,
                    revision,
                    library,
                    logger,
                    cancellationToken
                );
            }

            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                lock (entry.Sync)
                {
                    cached = entry.Decision;
                    revision = entry.Revision;
                }

                if (cached is null)
                {
                    ArchiveDecision decision =
                        await ArchiveFileSafety.EvaluateLibraryRootAliasesForMutationAsync(
                            library.NotUpscaledLibraryPath,
                            library.UpscaledLibraryPath,
                            logger,
                            cancellationToken
                        );
                    lock (entry.Sync)
                    {
                        entry.Decision = decision;
                        entry.Revision++;
                    }

                    return decision;
                }

                existingDecision = cached.Value;
            }
            finally
            {
                entry.Gate.Release();
            }

            return await RevalidateRootMutationDecisionAsync(
                entry,
                existingDecision,
                revision,
                library,
                logger,
                cancellationToken
            );
        }

        private static async Task<ArchiveDecision> RevalidateRootMutationDecisionAsync(
            RootGuardEntry entry,
            ArchiveDecision cached,
            int observedRevision,
            Library library,
            ILogger logger,
            CancellationToken cancellationToken
        )
        {
            if (cached.Action != ArchiveMutationDecision.Proceed)
            {
                // A cached refusal/unavailability stays fail-closed for the whole scan and never
                // authorizes a mutation attempt.
                return cached;
            }

            ArchiveDecision scanDecision =
                await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
                    library.NotUpscaledLibraryPath,
                    library.UpscaledLibraryPath,
                    logger,
                    cancellationToken
                );
            if (scanDecision.Action == ArchiveMutationDecision.Proceed)
            {
                lock (entry.Sync)
                {
                    if (entry.Decision == cached && entry.Revision == observedRevision)
                    {
                        return cached;
                    }
                }

                return new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    "the library root mutation policy cache changed during validation; failing closed"
                );
            }

            // Roots became missing, equal, symlinked or ambiguous mid-scan: invalidate the cached
            // proceed so the next attempt re-probes, and fail this operation closed.
            lock (entry.Sync)
            {
                if (entry.Decision == cached)
                {
                    entry.Decision = null;
                    entry.Revision++;
                }
            }

            return scanDecision;
        }

        public bool TryRunSafetyArtifactSurfaceOnce(Library library, Action<HashSet<string>> run)
        {
            var key = new SafetyArtifactRootKey(
                library.Id,
                library.NotUpscaledLibraryPath ?? string.Empty,
                library.UpscaledLibraryPath ?? string.Empty
            );
            SafetyArtifactState state = _safetySurfaces.GetOrAdd(
                key,
                static _ => new SafetyArtifactState()
            );
            lock (state.Sync)
            {
                if (state.Surfaced && !state.Dirty)
                {
                    return false;
                }

                state.Surfaced = true;
                state.Dirty = false;
                try
                {
                    run(state.SeenArtifactPaths);
                    return true;
                }
                catch
                {
                    state.Dirty = true;
                    throw;
                }
            }
        }

        public void MarkSafetyArtifactsDirty(Library? library)
        {
            if (library is null)
            {
                return;
            }

            var key = new SafetyArtifactRootKey(
                library.Id,
                library.NotUpscaledLibraryPath ?? string.Empty,
                library.UpscaledLibraryPath ?? string.Empty
            );
            SafetyArtifactState state = _safetySurfaces.GetOrAdd(
                key,
                static _ => new SafetyArtifactState()
            );
            lock (state.Sync)
            {
                state.Dirty = true;
            }
        }

        public ResolvedLibraryRoots GetResolvedLibraryRoots(Library library)
        {
            var key = new LibraryRootKey(
                library.Id,
                library.NotUpscaledLibraryPath ?? string.Empty,
                library.UpscaledLibraryPath ?? string.Empty
            );
            return _resolvedRoots.GetOrAdd(
                key,
                static (_, currentLibrary) => ComputeResolvedLibraryRoots(currentLibrary),
                library
            );
        }

        public static ResolvedLibraryRoots ComputeResolvedLibraryRoots(Library library)
        {
            string rawNotRoot = library.NotUpscaledLibraryPath;
            string resolvedNotRoot = string.IsNullOrEmpty(rawNotRoot)
                ? string.Empty
                : ArchiveFileSafety.ResolvePhysicalPath(rawNotRoot);
            string? resolvedUpscaledRoot = null;
            if (!string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
            {
                resolvedUpscaledRoot = ArchiveFileSafety.ResolvePhysicalPath(
                    library.UpscaledLibraryPath
                );
            }

            bool notRootSameOrUnderUpscaled =
                resolvedUpscaledRoot is not null
                && !string.IsNullOrEmpty(resolvedNotRoot)
                && ArchiveFileSafety.IsSameOrUnderResolvedDirectory(
                    resolvedNotRoot,
                    resolvedUpscaledRoot
                );
            bool upscaledRootSameOrUnderNotRoot =
                resolvedUpscaledRoot is not null
                && !string.IsNullOrEmpty(resolvedNotRoot)
                && ArchiveFileSafety.IsSameOrUnderResolvedDirectory(
                    resolvedUpscaledRoot,
                    resolvedNotRoot
                );
            return new ResolvedLibraryRoots(
                resolvedNotRoot,
                resolvedUpscaledRoot,
                notRootSameOrUnderUpscaled,
                upscaledRootSameOrUnderNotRoot
            );
        }

        public IntegrityCounters? Counters { get; set; }

        public RootFilenameCandidateSnapshot SearchRootByFileName(string root, string? fileName)
        {
            string key = NormalizeRootKey(root);
            RootFilenameEntry entry = _rootFilenameIndexes.GetOrAdd(key, _ => new RootFilenameEntry(
                root,
                Counters
            ));
            lock (entry.Sync)
            {
                if (entry.Index is null || entry.Dirty)
                {
                    entry.Rebuild();
                }

                return entry.Snapshot(fileName);
            }
        }

        public void ApplySuccessfulFileMove(string? sourcePath, string? targetPath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetPath))
            {
                return;
            }

            if (PathsNormalizeEqual(sourcePath, targetPath))
            {
                return;
            }

            foreach (RootFilenameEntry entry in SnapshotFilenameEntries())
            {
                bool sourceAffected = IsPathUnderRoot(sourcePath, entry.Root);
                bool targetAffected = IsPathUnderRoot(targetPath, entry.Root);
                if (!sourceAffected && !targetAffected)
                {
                    continue;
                }

                lock (entry.Sync)
                {
                    if (entry.Index is null || !entry.Index.Complete)
                    {
                        entry.Dirty = true;
                        continue;
                    }

                    if (sourceAffected)
                    {
                        RemovePath(entry.Index.Map, sourcePath);
                    }

                    if (targetAffected)
                    {
                        AddPath(entry.Index.Map, targetPath);
                    }
                }
            }
        }

        public void ApplySuccessfulFileDelete(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            foreach (RootFilenameEntry entry in SnapshotFilenameEntries())
            {
                if (!IsPathUnderRoot(path, entry.Root))
                {
                    continue;
                }

                lock (entry.Sync)
                {
                    if (entry.Index is null || !entry.Index.Complete)
                    {
                        entry.Dirty = true;
                        continue;
                    }

                    RemovePath(entry.Index.Map, path);
                }
            }
        }

        public void InvalidateFilenameIndexesForPaths(params string?[] paths)
        {
            RootFilenameEntry[] entries = SnapshotFilenameEntries();
            foreach (RootFilenameEntry entry in entries)
            {
                bool affected = false;
                foreach (string? path in paths)
                {
                    if (!string.IsNullOrWhiteSpace(path) && IsPathUnderRoot(path, entry.Root))
                    {
                        affected = true;
                        break;
                    }
                }

                if (!affected)
                {
                    continue;
                }

                lock (entry.Sync)
                {
                    if (entry.Index is not null)
                    {
                        entry.Dirty = true;
                    }
                }
            }
        }

        private RootFilenameEntry[] SnapshotFilenameEntries()
        {
            if (_rootFilenameIndexes.IsEmpty)
            {
                return [];
            }

            return _rootFilenameIndexes.Values.ToArray();
        }

        private static string NormalizeRootKey(string root) =>
            PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized)
                ? normalized
                : root;

        private static bool PathsNormalizeEqual(string left, string right)
        {
            try
            {
                if (
                    !PhysicalPathResolver.TryNormalizeFullPath(left, out string fullLeft)
                    || !PhysicalPathResolver.TryNormalizeFullPath(right, out string fullRight)
                )
                {
                    return false;
                }

                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return string.Equals(fullLeft, fullRight, comparison);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsPathUnderRoot(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
            {
                return false;
            }

            try
            {
                if (
                    !PhysicalPathResolver.TryNormalizeFullPath(path, out string fullPath)
                    || !PhysicalPathResolver.TryNormalizeFullPath(root, out string fullRoot)
                )
                {
                    return false;
                }

                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (string.Equals(fullPath, fullRoot, comparison))
                {
                    return true;
                }

                string prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                    ? fullRoot
                    : fullRoot + Path.DirectorySeparatorChar;
                return fullPath.Length > prefix.Length && fullPath.StartsWith(prefix, comparison);
            }
            catch
            {
                return false;
            }
        }

        private static void RemovePath(Dictionary<string, List<string>> map, string path)
        {
            string fileName = Path.GetFileName(path);
            if (
                string.IsNullOrEmpty(fileName) || !map.TryGetValue(fileName, out List<string>? list)
            )
            {
                return;
            }

            list.RemoveAll(existing => PathsNormalizeEqual(existing, path));
            if (list.Count == 0)
            {
                map.Remove(fileName);
            }
        }

        private static void AddPath(Dictionary<string, List<string>> map, string path)
        {
            string fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(fileName))
            {
                return;
            }

            if (!map.TryGetValue(fileName, out List<string>? list))
            {
                list = [];
                map.Add(fileName, list);
            }

            if (list.Any(existing => PathsNormalizeEqual(existing, path)))
            {
                return;
            }

            list.Add(path);
        }

        private sealed class LibraryGraphEntry
        {
            public readonly object Sync = new();
            public readonly SemaphoreSlim Gate = new(1, 1);
            public List<Manga>? Value;
        }

        private sealed class OwnedSeriesTitlesEntry
        {
            public readonly object Sync = new();
            public readonly SemaphoreSlim Gate = new(1, 1);
            public HashSet<string>? Value;
        }

        private sealed class RootGuardEntry
        {
            public readonly object Sync = new();
            public readonly SemaphoreSlim Gate = new(1, 1);
            public ArchiveDecision? Decision;
            public int Revision;
        }

        private sealed class SafetyArtifactState
        {
            public readonly object Sync = new();
            public readonly HashSet<string> SeenArtifactPaths = new(StringComparer.Ordinal);
            public bool Surfaced;
            public bool Dirty;
        }

        private sealed class RootFilenameEntry
        {
            public readonly object Sync = new();
            public readonly string Root;
            private readonly IntegrityCounters? _counters;
            public RootFilenameData? Index;
            public bool Dirty;
            public long Sequence;

            public RootFilenameEntry(string root, IntegrityCounters? counters)
            {
                Root = root;
                _counters = counters;
            }

            public void Rebuild()
            {
                _counters?.IncrementFilenameMapBuild(Root);
                Index = BuildRootFilenameData(Root);
                Dirty = false;
                Sequence++;
            }

            public RootFilenameCandidateSnapshot Snapshot(string? fileName)
            {
                if (Index is null)
                {
                    return new([], Complete: false, Error: null, Sequence);
                }

                return Index.CreateSnapshot(fileName, Sequence);
            }
        }

        private static RootFilenameData BuildRootFilenameData(string root)
        {
            var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            bool complete = false;
            Exception? error = null;
            try
            {
                foreach (
                    string entry in Directory.EnumerateFileSystemEntries(
                        root,
                        "*",
                        SearchOption.AllDirectories
                    )
                )
                {
                    string name = Path.GetFileName(entry);
                    if (!map.TryGetValue(name, out List<string>? list))
                    {
                        list = [];
                        map.Add(name, list);
                    }

                    list.Add(entry);
                }

                complete = true;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            return new RootFilenameData(map, complete, error);
        }

        private sealed record RootFilenameData(
            Dictionary<string, List<string>> Map,
            bool Complete,
            Exception? Error
        )
        {
            public RootFilenameCandidateSnapshot CreateSnapshot(string? fileName, long sequence)
            {
                IReadOnlyList<string> paths =
                    !string.IsNullOrEmpty(fileName)
                    && Map.TryGetValue(fileName, out List<string>? list)
                    && list.Count > 0
                        ? list.ToArray()
                        : Array.Empty<string>();
                return new(paths, Complete, Error, sequence);
            }
        }

        private sealed class MutationEpochEntry
        {
            public readonly object Sync = new();
            public readonly SemaphoreSlim Gate = new(1, 1);
            public LibraryMutationCommitEpoch? Epoch;
        }

        private sealed class CandidateOwnershipSnapshotEntry
        {
            public readonly object Sync = new();
            public readonly SemaphoreSlim Gate = new(1, 1);
            public CandidateOwnershipTitleSnapshot? Value;
        }

        private sealed class EpochRootFilenameState
        {
            public readonly object Sync = new();
            public required string Root { get; init; }
            public RootFilenameData? Data;
            public bool Dirty;
            public long Sequence;
        }

        /// <summary>
        /// Cached library-wide mutation epoch snapshot: one fresh complete original archive index,
        /// row path inventory and lazy complete per-root filename maps that receive the same
        /// move/delete/create deltas as the filesystem mutations. The library mutation gate is NOT
        /// held between mutation batches; each mutation operation acquires a batch lease, verifies
        /// this snapshot is still current under the gate, reloads/reloads-or-poisons when a writer
        /// advanced the versions, and publishes its version bump while still holding the gate when
        /// the batch completes. External writers can still race the filesystem, which is why
        /// evaluation remains fail-closed on any incomplete or unverifiable state.
        /// </summary>
        internal sealed class LibraryMutationCommitEpoch : IAsyncDisposable, IDisposable
        {
            private readonly object _sync = new();
            private readonly SemaphoreSlim _reloadGate = new(1, 1);
            private readonly LibraryScanCache? _cache;
            private readonly Library _library;
            private readonly IntegrityCounters _counters;
            private readonly object _rootMapsSync = new();
            private readonly Dictionary<string, EpochRootFilenameState> _rootMaps = new(
                StringComparer.Ordinal
            );
            private OriginalArchiveIndex? _index;
            private LibraryMutationBatch? _activeBatch;
            private bool _poisoned;
            private bool _disposed;
            private bool _hasUnsyncedSharedIndexDelta;

            /// <summary>
            /// Fresh chapter id -> normalized expected original row path inventory loaded once at
            /// epoch creation (and refreshed on a reload). Used only to detect a missing DB row path
            /// whose original may have been renamed/moved onto a mutation candidate. All access
            /// happens under <see cref="_sync" />.
            /// </summary>
            private Dictionary<int, string> RowPathByChapter { get; set; } = new();

            /// <summary>
            /// Fresh chapter id -> manga id loaded with the row path inventory so moved-original
            /// conflict detection can be scoped to the candidate's owning series. All access happens
            /// under <see cref="_sync" />.
            /// </summary>
            private Dictionary<int, int> RowMangaIdByChapter { get; set; } = new();

            /// <summary>
            /// Normalized row file name -> chapter ids whose expected original row path has that
            /// file name. Lets moved-original conflict detection inspect only same-named candidate
            /// rows instead of scanning every chapter row per mutation. All access happens under
            /// <see cref="_sync" />.
            /// </summary>
            private Dictionary<string, List<int>> RowChapterIdsByRowFileName { get; set; } =
                new(RowFileNameComparer);

            private static StringComparer RowFileNameComparer =>
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal;

            private sealed record RowPathInventory(
                Dictionary<int, string> Paths,
                Dictionary<int, int> MangaIds
            );

            private LibraryMutationCommitEpoch(
                LibraryScanCache? cache,
                Library library,
                IntegrityCounters counters,
                OriginalArchiveIndex index,
                RowPathInventory rowPathInventory
            )
            {
                _cache = cache;
                _library = library;
                _counters = counters;
                _index = index;
                ApplyRowInventoryLocked(rowPathInventory);
                IsTransient = cache is null;
            }

            public bool IsTransient { get; }

            public int LibraryId => _library.Id;

            /// <summary>
            /// The library mutation batch currently held by the logical mutation operation that is
            /// using this epoch. Only one mutation batch per library can be held at a time because
            /// the library gate serialises them.
            /// </summary>
            internal LibraryMutationBatch Batch =>
                _activeBatch
                ?? throw new InvalidOperationException(
                    "no library mutation batch is currently held for this epoch"
                );

            /// <summary>
            /// The currently held batch scope for this epoch, set by the checker's batch lease
            /// manager and activated in the awaiting caller's context. Null when no batch is held.
            /// </summary>
            internal ActiveMutationBatch? ActiveBatchScope { get; set; }

            internal void AttachBatch(LibraryMutationBatch batch)
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _activeBatch = batch;
                }
            }

            internal void DetachBatch(LibraryMutationBatch batch)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_activeBatch, batch))
                    {
                        _activeBatch = null;
                    }
                }
            }

            public bool IsDisposed
            {
                get
                {
                    lock (_sync)
                    {
                        return _disposed;
                    }
                }
            }

            public bool IsUsable => CurrentIndex is not null;

            public bool IsPoisoned
            {
                get
                {
                    lock (_sync)
                    {
                        return _poisoned;
                    }
                }
            }

            public OriginalArchiveIndex? CurrentIndex
            {
                get
                {
                    lock (_sync)
                    {
                        if (_disposed || _poisoned)
                        {
                            return null;
                        }

                        OriginalArchiveIndex? current = _index;
                        if (current is null || current.IsStale || !current.IsComplete)
                        {
                            return null;
                        }

                        return current;
                    }
                }
            }

            /// <summary>
            /// Creates a new epoch snapshot while the caller already holds the library mutation gate
            /// (through a <see cref="LibraryMutationBatch" />). Does not acquire or own the gate, and
            /// does not mark the batch as mutated. On failure returns null without throwing for
            /// non-cancellation errors; cancellation propagates.
            /// </summary>
            internal static async Task<(
                LibraryMutationCommitEpoch? Epoch,
                OriginalArchiveIndex? Index,
                string? FailureReason
            )> CreateUnderHeldBatchAsync(
                LibraryScanCache? cache,
                ApplicationDbContext context,
                Library library,
                IntegrityCounters counters,
                CancellationToken cancellationToken
            )
            {
                (OriginalArchiveIndex? loaded, RowPathInventory? rowPaths, string? failure) =
                    await TryLoadFreshSnapshotAsync(
                        cache,
                        context,
                        library,
                        counters,
                        cancellationToken
                    );
                if (loaded is null || rowPaths is null)
                {
                    return (
                        null,
                        null,
                        failure ?? "the fresh original archive index is unavailable"
                    );
                }

                counters.IncrementEpochCreate();
                var epoch = new LibraryMutationCommitEpoch(
                    cache,
                    library,
                    counters,
                    loaded,
                    rowPaths
                );
                return (epoch, loaded, null);
            }

            private static async Task<(
                OriginalArchiveIndex? Index,
                RowPathInventory? Rows,
                string? FailureReason
            )> TryLoadFreshSnapshotAsync(
                LibraryScanCache? cache,
                ApplicationDbContext context,
                Library library,
                IntegrityCounters counters,
                CancellationToken cancellationToken
            )
            {
                cache?.InvalidateCachesForMutationEpoch();
                counters.IncrementEpochIndexLoad();
                OriginalArchiveIndex loaded;
                try
                {
                    loaded = await OriginalArchiveIndex.LoadForLibraryAsync(
                        context,
                        library,
                        cancellationToken
                    );
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (
                        null,
                        null,
                        $"could not load a fresh original archive index: {ex.Message}"
                    );
                }

                if (loaded is null)
                {
                    return (null, null, "the fresh original archive index was null");
                }

                if (loaded.IsStale || !loaded.IsComplete)
                {
                    string reason = loaded.IsStale
                        ? "the fresh original archive index is already stale"
                        : $"the fresh original archive index is incomplete ({loaded.FailureReason ?? "unknown load failure"})";
                    loaded.Invalidate();
                    return (null, null, reason);
                }

                RowPathInventory rowPaths;
                try
                {
                    rowPaths = await LoadRowPathInventoryAsync(context, library, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    loaded.Invalidate();
                    throw;
                }
                catch (Exception ex)
                {
                    loaded.Invalidate();
                    return (
                        null,
                        null,
                        $"could not load the fresh chapter row path inventory: {ex.Message}"
                    );
                }

                return (loaded, rowPaths, null);
            }

            /// <summary>
            /// Called with the library mutation gate held: verifies this snapshot is still current
            /// for every covered root (not stale, complete, captured versions still match and cover
            /// the roots) and reloads a fresh index/row inventory and clears derived maps when
            /// another writer advanced the versions. Returns false (and poisons the epoch) when a
            /// fresh complete load cannot be produced; fail closed.
            /// </summary>
            internal async Task<bool> EnsureCurrentUnderHeldBatchAsync(
                ApplicationDbContext context,
                CancellationToken cancellationToken
            )
            {
                await _reloadGate.WaitAsync(cancellationToken);
                try
                {
                    bool alreadyCurrent;
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            return false;
                        }

                        alreadyCurrent = !_poisoned && IsIndexCurrentLocked(_index);
                    }

                    if (alreadyCurrent)
                    {
                        return true;
                    }

                    (OriginalArchiveIndex? loaded, RowPathInventory? rowPaths, string? failure) =
                        await TryLoadFreshSnapshotAsync(
                            _cache,
                            context,
                            _library,
                            _counters,
                            cancellationToken
                        );
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            loaded?.Invalidate();
                            return false;
                        }

                        OriginalArchiveIndex? previous = _index;
                        if (loaded is null || rowPaths is null)
                        {
                            previous?.Invalidate();
                            PoisonLocked();
                            return false;
                        }

                        _index = loaded;
                        _poisoned = false;
                        _hasUnsyncedSharedIndexDelta = false;
                        ApplyRowInventoryLocked(rowPaths);
                        previous?.Invalidate();
                        ClearRootMapsLocked();
                        return true;
                    }
                }
                finally
                {
                    _reloadGate.Release();
                }
            }

            private bool IsIndexCurrentLocked(OriginalArchiveIndex? index)
            {
                string?[] roots = [_library.NotUpscaledLibraryPath, _library.UpscaledLibraryPath];
                return OriginalArchiveIndex.TryValidateVersionedSnapshot(index, roots, out _);
            }

            /// <summary>
            /// Publishes this batch's mutation version while the gate is still held and re-captures
            /// the epoch's version baseline only when the cached index deltas and any built root
            /// filename maps fully reflect the completed mutation. Returns false (and poisons the
            /// epoch) when the snapshot cannot be proven to reflect the write.
            /// </summary>
            internal bool PublishBatchMutationVersionAndRefreshBaseline(LibraryMutationBatch batch)
            {
                lock (_sync)
                {
                    if (_disposed || _poisoned)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? current = _index;
                    if (current is null || current.IsStale || !current.IsComplete)
                    {
                        PoisonLocked();
                        return false;
                    }

                    if (!AllBuiltRootFilenameMapsReflectCurrentStateLocked())
                    {
                        PoisonLocked();
                        return false;
                    }

                    batch.PublishMutationVersion();
                    string?[] roots =
                    [
                        _library.NotUpscaledLibraryPath,
                        _library.UpscaledLibraryPath,
                    ];
                    if (!current.RefreshMutationVersionBaseline(roots))
                    {
                        PoisonLocked();
                        return false;
                    }

                    bool unsyncedSharedIndex = _hasUnsyncedSharedIndexDelta;
                    _hasUnsyncedSharedIndexDelta = false;
                    if (_cache is not null)
                    {
                        if (unsyncedSharedIndex)
                        {
                            InvalidateSharedOriginalIndex(_library, _cache);
                        }
                        else
                        {
                            _cache.RefreshCachedOriginalIndexBaselineIfCurrent(_library.Id, roots);
                        }
                    }

                    return true;
                }
            }

            private bool AllBuiltRootFilenameMapsReflectCurrentStateLocked()
            {
                lock (_rootMapsSync)
                {
                    foreach (EpochRootFilenameState state in _rootMaps.Values)
                    {
                        lock (state.Sync)
                        {
                            if (state.Dirty)
                            {
                                return false;
                            }

                            if (state.Data is not null && !state.Data.Complete)
                            {
                                return false;
                            }
                        }
                    }
                }

                return true;
            }

            private static async Task<RowPathInventory> LoadRowPathInventoryAsync(
                ApplicationDbContext context,
                Library library,
                CancellationToken cancellationToken
            )
            {
                var paths = new Dictionary<int, string>();
                var mangaIds = new Dictionary<int, int>();
                string? notRoot = library.NotUpscaledLibraryPath;
                if (string.IsNullOrWhiteSpace(notRoot))
                {
                    return new RowPathInventory(paths, mangaIds);
                }

                var rows = await context
                    .Chapters.AsNoTracking()
                    .Where(c => c.Manga!.Library!.Id == library.Id)
                    .Select(c => new
                    {
                        c.Id,
                        c.MangaId,
                        c.RelativePath,
                    })
                    .ToListAsync(cancellationToken);
                foreach (var row in rows)
                {
                    if (row.Id <= 0 || string.IsNullOrWhiteSpace(row.RelativePath))
                    {
                        continue;
                    }

                    try
                    {
                        string combined = Path.Combine(notRoot, row.RelativePath);
                        if (
                            PhysicalPathResolver.TryNormalizeFullPath(
                                combined,
                                out string normalized
                            )
                        )
                        {
                            paths[row.Id] = normalized;
                            mangaIds[row.Id] = row.MangaId;
                        }
                    }
                    catch
                    {
                        // An unconstructable row path cannot take part in moved-original detection.
                    }
                }

                return new RowPathInventory(paths, mangaIds);
            }

            private void ApplyRowInventoryLocked(RowPathInventory inventory)
            {
                RowPathByChapter = inventory.Paths;
                RowMangaIdByChapter = inventory.MangaIds;
                RowChapterIdsByRowFileName = new Dictionary<string, List<int>>(RowFileNameComparer);
                foreach (KeyValuePair<int, string> pair in inventory.Paths)
                {
                    IndexRowFileNameLocked(pair.Key, pair.Value);
                }
            }

            private void IndexRowFileNameLocked(int chapterId, string rowPath)
            {
                string? fileName = TryGetRowFileName(rowPath);
                if (fileName is null)
                {
                    return;
                }

                if (!RowChapterIdsByRowFileName.TryGetValue(fileName, out List<int>? chapterIds))
                {
                    chapterIds = [];
                    RowChapterIdsByRowFileName[fileName] = chapterIds;
                }

                if (!chapterIds.Contains(chapterId))
                {
                    chapterIds.Add(chapterId);
                }
            }

            private void UnindexRowFileNameLocked(int chapterId, string rowPath)
            {
                string? fileName = TryGetRowFileName(rowPath);
                if (fileName is null)
                {
                    return;
                }

                if (RowChapterIdsByRowFileName.TryGetValue(fileName, out List<int>? chapterIds))
                {
                    chapterIds.Remove(chapterId);
                    if (chapterIds.Count == 0)
                    {
                        RowChapterIdsByRowFileName.Remove(fileName);
                    }
                }
            }

            private static string? TryGetRowFileName(string? rowPath)
            {
                if (string.IsNullOrWhiteSpace(rowPath))
                {
                    return null;
                }

                try
                {
                    string fileName = Path.GetFileName(rowPath);
                    return string.IsNullOrEmpty(fileName) ? null : fileName;
                }
                catch
                {
                    return null;
                }
            }

            private void RemoveRowPathLocked(int chapterId)
            {
                if (RowPathByChapter.TryGetValue(chapterId, out string? existingPath))
                {
                    UnindexRowFileNameLocked(chapterId, existingPath);
                }

                RowPathByChapter.Remove(chapterId);
                RowMangaIdByChapter.Remove(chapterId);
            }

            private static string? NormalizeRowPath(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return null;
                }

                try
                {
                    return PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized)
                        ? normalized
                        : path;
                }
                catch
                {
                    return null;
                }
            }

            private static StringComparison PathComponentComparison =>
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

            private static bool PathComponentEquals(string? left, string? right) =>
                !string.IsNullOrEmpty(left)
                && !string.IsNullOrEmpty(right)
                && string.Equals(left, right, PathComponentComparison);

            /// <summary>
            /// Returns a fail-closed refusal reason when <paramref name="candidatePath" /> exists and
            /// may be a protected original that was renamed/moved away from a missing DB row path:
            /// the candidate neither matches nor aliases any indexed entry (which the index
            /// evaluation already handles with proper owner/conflict semantics), yet it has the same
            /// file name as a chapter row path that is now absent from the filesystem. The check is
            /// scoped to the candidate's series: a row is considered when the mutating
            /// <paramref name="ownerChapterId" /> is that row's chapter, or when the candidate's
            /// directory relative to its containing root is owned by that row manga's titles
            /// (primary/other titles from the fresh index). This closes the concurrent-rename gap a
            /// fresh DB-path index alone cannot see without refusing unrelated same-named files in
            /// another series. External writers still have the unavoidable TOCTOU window between
            /// this check and the filesystem mutation; cooperative in-process writers are serialized
            /// by the library gate.
            /// </summary>
            public string? FindMovedOriginalConflict(
                string? candidatePath,
                OriginalArchiveIndex index,
                int ownerChapterId,
                bool operationTargetsOwnOriginal = false
            ) =>
                FindMovedOriginalConflictCore(
                    candidatePath,
                    index,
                    ignoredRowChapterId: null,
                    ownerChapterId,
                    operationTargetsOwnOriginal
                );

            public string? FindMovedOriginalConflictIgnoringChapter(
                string? candidatePath,
                OriginalArchiveIndex index,
                int ignoredRowChapterId,
                int ownerChapterId,
                bool operationTargetsOwnOriginal = false
            ) =>
                FindMovedOriginalConflictCore(
                    candidatePath,
                    index,
                    ignoredRowChapterId > 0 ? ignoredRowChapterId : null,
                    ownerChapterId,
                    operationTargetsOwnOriginal
                );

            private string? FindMovedOriginalConflictCore(
                string? candidatePath,
                OriginalArchiveIndex index,
                int? ignoredRowChapterId,
                int ownerChapterId,
                bool operationTargetsOwnOriginal
            )
            {
                if (string.IsNullOrWhiteSpace(candidatePath) || index is null)
                {
                    return null;
                }

                string? normalizedCandidate = NormalizeRowPath(candidatePath);
                if (normalizedCandidate is null || !Path.IsPathRooted(normalizedCandidate))
                {
                    return null;
                }

                string candidateFileName;
                try
                {
                    candidateFileName = Path.GetFileName(normalizedCandidate);
                }
                catch
                {
                    return null;
                }

                if (string.IsNullOrEmpty(candidateFileName))
                {
                    return null;
                }

                // Index by normalized file name: only rows whose expected original has this file
                // name can conflict, so a mutation never scans the whole library row inventory.
                List<(int ChapterId, string RowPath, int MangaId)> rows;
                lock (_sync)
                {
                    if (_disposed || _poisoned)
                    {
                        return null;
                    }

                    if (
                        !RowChapterIdsByRowFileName.TryGetValue(
                            candidateFileName,
                            out List<int>? chapterIds
                        )
                        || chapterIds.Count == 0
                    )
                    {
                        return null;
                    }

                    rows = new List<(int, string, int)>(chapterIds.Count);
                    foreach (int chapterId in chapterIds)
                    {
                        if (ignoredRowChapterId is int ignored && chapterId == ignored)
                        {
                            continue;
                        }

                        if (!RowPathByChapter.TryGetValue(chapterId, out string? rowPath))
                        {
                            continue;
                        }

                        RowMangaIdByChapter.TryGetValue(chapterId, out int rowMangaId);
                        rows.Add((chapterId, rowPath, rowMangaId));
                    }
                }

                if (rows.Count == 0)
                {
                    return null;
                }

                // Candidate directory ownership depends only on the candidate's position and each
                // manga's titles; cache the per-manga answer for this candidate instead of
                // re-escaping titles for every row.
                string candidateDirectory = string.Empty;
                string? candidateFirstSegment = null;
                bool candidateRootKnown = false;
                foreach (
                    string? rawRoot in new[]
                    {
                        _library.NotUpscaledLibraryPath,
                        _library.UpscaledLibraryPath,
                    }
                )
                {
                    if (string.IsNullOrWhiteSpace(rawRoot))
                    {
                        continue;
                    }

                    if (
                        !PhysicalPathResolver.TryNormalizeFullPath(
                            rawRoot,
                            out string normalizedRoot
                        )
                    )
                    {
                        continue;
                    }

                    if (
                        !ArchiveFileSafety.IsStrictlyUnderDirectory(
                            normalizedCandidate,
                            normalizedRoot
                        )
                    )
                    {
                        continue;
                    }

                    try
                    {
                        string relative = Path.GetRelativePath(normalizedRoot, normalizedCandidate);
                        candidateDirectory = Path.GetDirectoryName(relative) ?? string.Empty;
                        candidateFirstSegment =
                            LibraryIntegrityFileOperations.GetFirstDirectorySegment(relative);
                        candidateRootKnown = true;
                    }
                    catch
                    {
                        candidateDirectory = string.Empty;
                        candidateFirstSegment = null;
                        candidateRootKnown = false;
                    }

                    break;
                }

                var directoryOwnershipByManga = new Dictionary<int, bool>();
                bool CandidateDirectoryOwnedByManga(int mangaId)
                {
                    if (directoryOwnershipByManga.TryGetValue(mangaId, out bool cached))
                    {
                        return cached;
                    }

                    bool owned = false;
                    if (candidateRootKnown && mangaId > 0)
                    {
                        IReadOnlyList<string>? titles = index.GetTitlesForManga(mangaId);
                        if (titles is not null && titles.Count > 0)
                        {
                            foreach (string? title in titles)
                            {
                                if (string.IsNullOrEmpty(title))
                                {
                                    continue;
                                }

                                string escaped;
                                try
                                {
                                    escaped = PathEscaper.EscapeDirectoryName(title);
                                }
                                catch
                                {
                                    escaped = title;
                                }

                                if (
                                    PathComponentEquals(candidateDirectory, title)
                                    || PathComponentEquals(candidateDirectory, escaped)
                                    || (
                                        candidateFirstSegment is not null
                                        && (
                                            PathComponentEquals(candidateFirstSegment, title)
                                            || PathComponentEquals(candidateFirstSegment, escaped)
                                        )
                                    )
                                )
                                {
                                    owned = true;
                                    break;
                                }
                            }
                        }
                    }

                    directoryOwnershipByManga[mangaId] = owned;
                    return owned;
                }

                bool candidateExists;
                try
                {
                    candidateExists =
                        File.Exists(normalizedCandidate)
                        || ArchiveFileSafety.IsExistingDirectoryEntryOrLink(normalizedCandidate)
                        || ArchiveFileSafety.IsUnresolvableLinkEntry(normalizedCandidate);
                }
                catch
                {
                    return $"candidate '{candidatePath}' could not be inspected for a moved-original conflict; refusing to mutate";
                }

                if (!candidateExists)
                {
                    return null;
                }

                OriginalAliasResult aliasResult = index.FindSameOrAliasPath(
                    normalizedCandidate,
                    excludedChapterId: null
                );
                if (aliasResult.Status == OriginalAliasStatus.Unverifiable)
                {
                    return $"candidate '{candidatePath}' could not be verified as distinct from protected original archive paths ({aliasResult.UnverifiableReason ?? "the original archive index could not be verified"}); refusing to mutate";
                }

                if (aliasResult.Status == OriginalAliasStatus.Match)
                {
                    OriginalArchiveEntry? matchedEntry = aliasResult.MatchedEntry;
                    bool ownedByOperation =
                        matchedEntry is not null
                        && (
                            (
                                ignoredRowChapterId is int ignored
                                && matchedEntry.ChapterId == ignored
                            )
                            || (
                                operationTargetsOwnOriginal
                                && ownerChapterId > 0
                                && matchedEntry.ChapterId == ownerChapterId
                            )
                        );
                    if (!ownedByOperation)
                    {
                        return $"candidate '{candidatePath}' matches protected original archive path '{matchedEntry?.Path ?? "(unknown)"}' owned by chapter {matchedEntry?.ChapterId.ToString() ?? "unknown"}; refusing to mutate";
                    }

                    return null;
                }

                foreach ((int chapterId, string rowPath, int rowMangaId) in rows)
                {
                    _counters.IncrementMovedOriginalConflictRowEvaluation();
                    if (ignoredRowChapterId is int ignored && chapterId == ignored)
                    {
                        continue;
                    }

                    string rowFileName;
                    try
                    {
                        rowFileName = Path.GetFileName(rowPath);
                    }
                    catch
                    {
                        continue;
                    }

                    if (
                        string.IsNullOrEmpty(rowFileName)
                        || !string.Equals(candidateFileName, rowFileName, PathComponentComparison)
                    )
                    {
                        continue;
                    }

                    bool sameOwnerChapter = ownerChapterId > 0 && ownerChapterId == chapterId;
                    if (!sameOwnerChapter && !CandidateDirectoryOwnedByManga(rowMangaId))
                    {
                        continue;
                    }

                    bool rowStillExists;
                    try
                    {
                        rowStillExists =
                            File.Exists(rowPath)
                            || ArchiveFileSafety.IsExistingDirectoryEntryOrLink(rowPath)
                            || ArchiveFileSafety.IsUnresolvableLinkEntry(rowPath);
                    }
                    catch
                    {
                        // An unverifiable row path is not proven absent; skip the conflict.
                        rowStillExists = true;
                    }

                    if (rowStillExists)
                    {
                        continue;
                    }

                    return $"candidate '{candidatePath}' may be the moved original archive expected at '{rowPath}' for chapter {chapterId}; refusing to mutate because the expected path is absent and the candidate has the same file name";
                }

                return null;
            }

            public bool ReplaceChapterEntries(int chapterId, IReadOnlyList<string> paths) =>
                TryReplaceChapterEntries(chapterId, paths);

            public bool MoveChapterPath(int chapterId, string sourcePath, string targetPath) =>
                TryMoveChapterPath(chapterId, sourcePath, targetPath);

            public bool RemoveChapterPath(int chapterId, string path) =>
                TryRemoveChapterPath(chapterId, path);

            public bool AddChapterPaths(int chapterId, IReadOnlyList<string> paths) =>
                TryAddChapterPaths(chapterId, paths);

            public bool TryReplaceChapterEntries(int chapterId, IReadOnlyList<string> newPaths)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? updated = current.TryReplaceChapterEntries(
                        chapterId,
                        newPaths
                    );
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    if (newPaths.Count > 0)
                    {
                        SetRowPathLocked(chapterId, newPaths[0]);
                    }
                    else
                    {
                        RemoveRowPathLocked(chapterId);
                    }

                    return true;
                }
            }

            private void SetRowPathLocked(int chapterId, string? path)
            {
                if (RowPathByChapter.TryGetValue(chapterId, out string? existingPath))
                {
                    UnindexRowFileNameLocked(chapterId, existingPath);
                }

                string? normalized = NormalizeRowPath(path);
                if (normalized is null || !Path.IsPathRooted(normalized))
                {
                    RowPathByChapter.Remove(chapterId);
                    return;
                }

                RowPathByChapter[chapterId] = normalized;
                IndexRowFileNameLocked(chapterId, normalized);
            }

            public bool TryMoveChapterPath(int chapterId, string sourcePath, string targetPath)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? updated = current.TryMoveChapterPath(
                        chapterId,
                        sourcePath,
                        targetPath
                    );
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    if (
                        RowPathByChapter.TryGetValue(chapterId, out string? mappedRowPath)
                        && EpochPathsMatch(mappedRowPath, sourcePath)
                    )
                    {
                        SetRowPathLocked(chapterId, targetPath);
                    }

                    return true;
                }
            }

            public bool TryRemoveChapterPath(int chapterId, string path)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? updated = current.TryRemoveChapterPath(chapterId, path);
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    if (
                        RowPathByChapter.TryGetValue(chapterId, out string? mappedRowPath)
                        && EpochPathsMatch(mappedRowPath, path)
                    )
                    {
                        RemoveRowPathLocked(chapterId);
                    }

                    return true;
                }
            }

            private void RemoveMappedRowPathLocked(int chapterId, string path)
            {
                if (
                    RowPathByChapter.TryGetValue(chapterId, out string? mappedRowPath)
                    && EpochPathsMatch(mappedRowPath, path)
                )
                {
                    RemoveRowPathLocked(chapterId);
                }
            }

            public bool TrySetRowMangaId(int chapterId, int mangaId)
            {
                if (chapterId <= 0 || mangaId <= 0)
                {
                    return false;
                }

                lock (_sync)
                {
                    if (_disposed || _poisoned || !RowPathByChapter.ContainsKey(chapterId))
                    {
                        return false;
                    }

                    RowMangaIdByChapter[chapterId] = mangaId;
                    return true;
                }
            }

            public bool TryRemoveChapterPathIfIndexed(int chapterId, string path)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    // HasChapterPath reports "not indexed" for a mutation-stale or unbacked
                    // snapshot (missing root/title metadata), so refuse both before the absence
                    // shortcut would otherwise treat an unusable snapshot as a successful no-op
                    // instead of failing closed like TryRemoveChapterPath.
                    if (
                        current.GetMutationStaleReason() is not null
                        || !current.IsChapterPathLookupUsable
                    )
                    {
                        PoisonLocked();
                        return false;
                    }

                    if (!current.HasChapterPath(chapterId, path))
                    {
                        return true;
                    }

                    OriginalArchiveIndex? updated = current.TryRemoveChapterPath(chapterId, path);
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    RemoveMappedRowPathLocked(chapterId, path);
                    return true;
                }
            }

            public bool TryAddChapterPaths(int chapterId, IReadOnlyList<string> paths)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? updated = current.TryAddChapterPaths(chapterId, paths);
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    // Keep the epoch row-path inventory consistent with the updated index: a
                    // chapter without an indexed row path yet adopts its first added path. An
                    // already tracked chapter keeps its existing DB row path (an added path is an
                    // additional indexed original alias, not a row relocation).
                    if (paths.Count > 0 && !RowPathByChapter.ContainsKey(chapterId))
                    {
                        SetRowPathLocked(chapterId, paths[0]);
                    }

                    return true;
                }
            }

            private static bool EpochPathsMatch(string? left, string? right)
            {
                if (ReferenceEquals(left, right))
                {
                    return true;
                }

                if (left is null || right is null)
                {
                    return false;
                }

                if (
                    PhysicalPathResolver.TryNormalizeFullPath(left, out string normalizedLeft)
                    && PhysicalPathResolver.TryNormalizeFullPath(right, out string normalizedRight)
                )
                {
                    return string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
                }

                return string.Equals(left, right, StringComparison.Ordinal);
            }

            private OriginalArchiveIndex? UsableIndexLocked()
            {
                if (_disposed || _poisoned)
                {
                    return null;
                }

                OriginalArchiveIndex? current = _index;
                if (current is null || current.IsStale || !current.IsComplete)
                {
                    return null;
                }

                return current;
            }

            private OriginalArchiveIndex RefreshCapturedBaselineLocked(OriginalArchiveIndex updated)
            {
                // The epoch holds the library mutation gate while applying its own deltas; re-capture
                // the current version baseline so its own under-gate snapshot stays current if this
                // batch has published (or a future per-batch worker publishes) a version bump.
                updated.RefreshMutationVersionBaseline([
                    _library.NotUpscaledLibraryPath,
                    _library.UpscaledLibraryPath,
                ]);
                _hasUnsyncedSharedIndexDelta = true;
                return updated;
            }

            internal void MarkSharedIndexSynchronized()
            {
                lock (_sync)
                {
                    _hasUnsyncedSharedIndexDelta = false;
                }
            }

            public void Poison()
            {
                lock (_sync)
                {
                    PoisonLocked();
                }
            }

            private void PoisonLocked()
            {
                _poisoned = true;
                OriginalArchiveIndex? old = _index;
                _index = null;
                old?.Invalidate();
                RowPathByChapter.Clear();
                RowMangaIdByChapter.Clear();
                RowChapterIdsByRowFileName.Clear();
                ClearRootMapsLocked();
            }

            private void ClearRootMapsLocked()
            {
                lock (_rootMapsSync)
                {
                    foreach (EpochRootFilenameState state in _rootMaps.Values)
                    {
                        lock (state.Sync)
                        {
                            state.Data = null;
                            state.Dirty = false;
                            state.Sequence++;
                        }
                    }
                }
            }

            private EpochRootFilenameState GetOrCreateRootState(string root)
            {
                string key = NormalizeRootKey(root);
                lock (_rootMapsSync)
                {
                    if (!_rootMaps.TryGetValue(key, out EpochRootFilenameState? state))
                    {
                        state = new EpochRootFilenameState { Root = root };
                        _rootMaps[key] = state;
                    }

                    return state;
                }
            }

            public RootFilenameCandidateSnapshot EnsureRootFilenameSnapshot(
                string root,
                string? fileName,
                bool forceFresh = false
            )
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    return new([], Complete: false, Error: null, 0);
                }

                bool usable;
                lock (_sync)
                {
                    usable = !_disposed && !_poisoned;
                }

                EpochRootFilenameState state = GetOrCreateRootState(root);
                lock (state.Sync)
                {
                    if (!usable)
                    {
                        return new([], Complete: false, Error: null, state.Sequence);
                    }

                    if (state.Data is null || state.Dirty || forceFresh)
                    {
                        bool provablyEmptyDirectory = false;
                        try
                        {
                            provablyEmptyDirectory =
                                Directory.Exists(state.Root)
                                && !Directory.EnumerateFileSystemEntries(state.Root).Any();
                        }
                        catch
                        {
                            // An unreadable root falls through to the recursive build, which records
                            // the incomplete enumeration and fails closed.
                        }

                        if (provablyEmptyDirectory)
                        {
                            // Completeness for an empty root needs no recursive enumeration (and no
                            // filename-map build): it provably contains no candidate paths.
                            state.Data = new RootFilenameData(
                                new Dictionary<string, List<string>>(StringComparer.Ordinal),
                                Complete: true,
                                Error: null
                            );
                        }
                        else
                        {
                            _counters.IncrementEpochFilenameMapBuild();
                            _counters.IncrementFilenameMapBuild(state.Root);
                            state.Data = BuildRootFilenameData(state.Root);
                        }

                        state.Dirty = false;
                        state.Sequence++;
                    }

                    return state.Data.CreateSnapshot(fileName, state.Sequence);
                }
            }

            public bool ValidateAllRootFilenameMapsComplete(
                IReadOnlyList<string> roots,
                out string? failureReason
            )
            {
                failureReason = null;
                if (roots.Count == 0)
                {
                    failureReason = "no configured library roots are available";
                    return false;
                }

                foreach (string root in roots)
                {
                    RootFilenameCandidateSnapshot snapshot = EnsureRootFilenameSnapshot(
                        root,
                        fileName: null
                    );
                    if (!snapshot.Complete)
                    {
                        failureReason =
                            $"the fresh filename map for library root '{root}' could not be completed ({snapshot.Error?.Message ?? "incomplete enumeration"})";
                        return false;
                    }
                }

                return true;
            }

            public RootFilenameCandidateSnapshot SearchRootFileName(
                string root,
                string? fileName
            ) => EnsureRootFilenameSnapshot(root, fileName);

            public void ApplyFileMove(string? sourcePath, string? targetPath)
            {
                if (
                    string.IsNullOrWhiteSpace(sourcePath)
                    || string.IsNullOrWhiteSpace(targetPath)
                    || PathsNormalizeEqual(sourcePath, targetPath)
                )
                {
                    return;
                }

                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    bool sourceAffected = IsPathUnderRoot(sourcePath, state.Root);
                    bool targetAffected = IsPathUnderRoot(targetPath, state.Root);
                    if (!sourceAffected && !targetAffected)
                    {
                        continue;
                    }

                    lock (state.Sync)
                    {
                        if (state.Data is null)
                        {
                            continue;
                        }

                        if (!state.Data.Complete)
                        {
                            state.Dirty = true;
                            continue;
                        }

                        if (sourceAffected)
                        {
                            RemovePath(state.Data.Map, sourcePath);
                        }

                        if (targetAffected)
                        {
                            AddPath(state.Data.Map, targetPath);
                        }
                    }
                }
            }

            public void ApplyFileDelete(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    if (!IsPathUnderRoot(path, state.Root))
                    {
                        continue;
                    }

                    lock (state.Sync)
                    {
                        if (state.Data is null)
                        {
                            continue;
                        }

                        if (!state.Data.Complete)
                        {
                            state.Dirty = true;
                            continue;
                        }

                        RemovePath(state.Data.Map, path);
                    }
                }
            }

            public void ApplyFileCreate(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    if (!IsPathUnderRoot(path, state.Root))
                    {
                        continue;
                    }

                    lock (state.Sync)
                    {
                        if (state.Data is null)
                        {
                            continue;
                        }

                        if (!state.Data.Complete)
                        {
                            state.Dirty = true;
                            continue;
                        }

                        AddPath(state.Data.Map, path);
                    }
                }
            }

            public void InvalidateFilenameMapsForPaths(params string?[] paths)
            {
                if (paths.Length == 0)
                {
                    return;
                }

                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    bool affected = false;
                    foreach (string? path in paths)
                    {
                        if (!string.IsNullOrWhiteSpace(path) && IsPathUnderRoot(path, state.Root))
                        {
                            affected = true;
                            break;
                        }
                    }

                    if (!affected)
                    {
                        continue;
                    }

                    lock (state.Sync)
                    {
                        if (state.Data is not null)
                        {
                            state.Dirty = true;
                        }
                    }
                }
            }

            public void InvalidateAllFilenameMaps()
            {
                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    lock (state.Sync)
                    {
                        if (state.Data is not null)
                        {
                            state.Dirty = true;
                        }
                    }
                }
            }

            private EpochRootFilenameState[] SnapshotRootStates()
            {
                lock (_rootMapsSync)
                {
                    return _rootMaps.Count == 0 ? [] : _rootMaps.Values.ToArray();
                }
            }

            public void Dispose()
            {
                lock (_sync)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    OriginalArchiveIndex? old = _index;
                    _index = null;
                    _poisoned = true;
                    _activeBatch = null;
                    old?.Invalidate();
                    RowPathByChapter.Clear();
                    RowMangaIdByChapter.Clear();
                    RowChapterIdsByRowFileName.Clear();
                    ClearRootMapsLocked();
                    _rootMaps.Clear();
                    _cache?.PoisonActiveMutationEpochIfSame(_library.Id, this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private readonly record struct RootGuardKey(
            int LibraryId,
            string NotUpscaledRoot,
            string UpscaledRoot
        );

        private readonly record struct SafetyArtifactRootKey(
            int LibraryId,
            string NotUpscaledRoot,
            string UpscaledRoot
        );

        private readonly record struct LibraryRootKey(
            int LibraryId,
            string NotUpscaledRoot,
            string UpscaledRoot
        );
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
                        scanCache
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
    private static bool IsSameOrAliasPath(string? left, string? right)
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

    private static CandidateOwnershipContext CreateCandidateOwnershipContext(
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
        LibraryScanCache? scanCache = null
    )
    {
        return await CheckOriginalIntegrity(dbContext, chapter, cancellationToken, scanCache);
    }

    private async Task<IntegrityCheckResult> CheckOriginalIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        Library library = chapter.Manga.Library;
        IReadOnlyCollection<string> mangaTitles = await GetOwnedSeriesTitlesAsync(
            context,
            chapter.Manga,
            logger,
            ct,
            scanCache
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
            ct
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

        // Fix image extensions if needed and enabled in configuration
        bool extensionsFixed = false;
        if (_fixImageExtensions && ArchiveRequiresImageExtensionFix(chapter.NotUpscaledFullPath))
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
                }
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
        try
        {
            Task<ExtractedMetadata>? metadataTask =
                metadataHandling.GetSeriesAndTitleFromComicInfoAsync(chapter.NotUpscaledFullPath);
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
        CancellationToken cancellationToken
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
                    searchSnapshot = new LibraryScanCache().SearchRootByFileName(
                        notRoot,
                        chapter.FileName
                    );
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
                    await context.SaveChangesAsync(cancellationToken);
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
        LibraryScanCache? scanCache = null
    )
    {
        return await CheckUpscaledIntegrity(dbContext, chapter, cancellationToken, scanCache);
    }

    private async Task<IntegrityCheckResult> CheckUpscaledIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        Library? library = chapter.Manga?.Library;
        string? upscaledRoot = string.IsNullOrEmpty(library?.UpscaledLibraryPath)
            ? null
            : library.UpscaledLibraryPath;
        IReadOnlyCollection<string> mangaTitles =
            library != null
                ? await GetOwnedSeriesTitlesAsync(context, chapter.Manga!, logger, ct, scanCache)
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
                            ct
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
                ct
            );

            return await CheckUpscaledArchiveValidity(context, chapter, ct, scanCache);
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
                    ct
                );
                return await CheckUpscaledArchiveValidity(context, chapter, ct, scanCache);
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
                    ct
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
            await context.SaveChangesAsync(ct);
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
        CancellationToken cancellationToken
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
                await context.SaveChangesAsync(cancellationToken);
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
        CancellationToken cancellationToken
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
                    RootFilenameCandidateSnapshot snapshot = scanCache is not null
                        ? scanCache.SearchRootByFileName(upscaledRoot, chapter.FileName)
                        : new LibraryScanCache().SearchRootByFileName(
                            upscaledRoot,
                            chapter.FileName
                        );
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
                await context.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                InvalidateSharedOriginalIndex(chapter.Manga.Library, scanCache);
                rowEpoch.Poison();
                throw;
            }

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
        LibraryScanCache? scanCache = null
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
                await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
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
                    await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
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

            // Fix image extensions in upscaled file if needed and enabled in configuration
            bool upscaledExtensionsFixed = false;
            if (_fixImageExtensions && ArchiveRequiresImageExtensionFix(chapter.UpscaledFullPath))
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
                    }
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

            if (await PagesEqualSafeAsync(chapter.NotUpscaledFullPath, chapter.UpscaledFullPath))
            {
                (ExtractedMetadata? metadata, bool metadataReadFailed) =
                    await TryReadMetadataDetailedAsync(chapter.UpscaledFullPath);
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
                await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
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
                            var repairTask = new RepairUpscaleTask(
                                chapter,
                                chapter.Manga.EffectiveUpscalerProfile
                            );
                            await taskQueue.EnqueueAsync(repairTask);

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
                        await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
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
                        var repairTask = new RepairUpscaleTask(
                            chapter,
                            chapter.Manga.EffectiveUpscalerProfile
                        );
                        await taskQueue.EnqueueAsync(repairTask);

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
                    await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
                }

                return IntegrityCheckResult.Invalid;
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

        // Load the chapter with minimal required relationships for logging and repair decisions
        var chapter = await context
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.Manga)
                .ThenInclude(m => m.UpscalerProfilePreference)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        if (chapter == null)
        {
            // Nothing to do; treat as no changes
            return false;
        }

        try
        {
            IntegrityCheckResult origIntegrity = await CheckOriginalIntegrity(
                context,
                chapter,
                cancellationToken,
                scanCache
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
                    chapter,
                    cancellationToken,
                    scanCache
                );
            }

            return origIntegrity != IntegrityCheckResult.Ok
                || upscaledIntegrity != IntegrityCheckResult.Ok;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An error occurred while checking integrity of chapter {chapterId}.",
                chapterId
            );
            return true; // conservative: treat as needing attention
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
                chapterProcessingService.MoveUpscaledFileToLibrary(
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

    private static List<string> GetDistinctConfiguredLibraryRoots(Library library)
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

    private static bool AreSameDatabase(ApplicationDbContext left, ApplicationDbContext right)
    {
        try
        {
            return string.Equals(
                    left.Database.ProviderName,
                    right.Database.ProviderName,
                    StringComparison.Ordinal
                )
                && string.Equals(
                    left.Database.GetConnectionString(),
                    right.Database.GetConnectionString(),
                    StringComparison.Ordinal
                );
        }
        catch
        {
            // If the database identity cannot be compared, prefer the fresh factory context.
            return true;
        }
    }

    /// <summary>
    /// Commits deferred missing-chapter removals under a single fresh mutation epoch. All intents
    /// are validated against fresh complete filename maps for every configured library root and
    /// the epoch's fresh complete original archive index: a chapter row (and its upscaled archive)
    /// is only removed when the current row still matches the observed intent, no expected original
    /// path exists, no fresh root filename search finds a verified owned original, and the fresh
    /// index proves the upscaled candidate safe to delete. Any unavailable/incomplete/poisoned
    /// epoch or incomplete root enumeration preserves every row and upscaled archive.
    /// </summary>
    /// <remarks>
    ///     Cooperative in-process writers that take the library mutation gate and use the archive
    ///     mutation boundary are serialized with this commit. External processes writing the same
    ///     library roots are not excluded between the fresh load/enumeration and a removal; this is
    ///     a known TOCTOU limitation, which is why every uncertain or incomplete observation fails
    ///     closed and preserves state.
    /// </remarks>
    private async Task<bool> CommitPendingMissingChaptersAsync(
        Library library,
        LibraryScanCache scanCache,
        CancellationToken ct
    )
    {
        List<MissingChapterIntent> intents = scanCache.TakeMissingChapterIntents();
        if (intents.Count == 0)
        {
            return false;
        }

        TestHooks?.BeforeMissingCommitValidation?.Invoke();

        await using ApplicationDbContext freshCommitContext =
            await dbContextFactory.CreateDbContextAsync(ct);
        ApplicationDbContext commitContext = AreSameDatabase(freshCommitContext, dbContext)
            ? freshCommitContext
            : dbContext;
        (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await EnsureMutationEpochAsync(commitContext, library, scanCache, ct);
        if (epochIndex is null || epoch is null)
        {
            logger.LogWarning(
                "Refusing to commit missing chapter removals for library {LibraryName}: a fresh complete original archive index under the library mutation gate is unavailable. Preserving every chapter row and upscaled archive.",
                library.Name
            );
            return false;
        }

        ActivateMutationBatchContext(epoch);
        try
        {
            List<string> roots = GetDistinctConfiguredLibraryRoots(library);
            if (!epoch.ValidateAllRootFilenameMapsComplete(roots, out string? rootFailure))
            {
                logger.LogWarning(
                    "Refusing to commit missing chapter removals for library {LibraryName}: {Reason}. Preserving every chapter row and upscaled archive.",
                    library.Name,
                    rootFailure
                );
                return false;
            }

            TestHooks?.AfterMissingCommitFilenameMapValidation?.Invoke();

            // Fresh root mutation policy revalidation for every relevant root (original and
            // upscaled when configured, plus fresh original availability for original-only
            // libraries) must pass before ANY row removal in this batch.
            if (
                !await EnsureRootAllowsMutationAsync(
                    library,
                    "missing chapter removal",
                    scanCache,
                    ct
                )
            )
            {
                logger.LogWarning(
                    "Refusing to commit missing chapter removals for library {LibraryName}: the library root mutation policy refused the removal after filename validation. Preserving every chapter row and upscaled archive.",
                    library.Name
                );
                return false;
            }

            // Precompute the library-wide ownership title snapshot once; the fresh epoch index is
            // supplied per intent so ownership checks never iterate all library series.
            CandidateOwnershipTitleSnapshot titleSnapshot =
                await scanCache.GetCandidateOwnershipTitleSnapshotAsync(
                    commitContext,
                    library,
                    _counters,
                    ct
                );

            // Load every intent's chapter row (with the navigation graphs the checks use) in one
            // query so the commit query count is bounded independent of the number of missing
            // chapters. Rows deleted/changed concurrently are rechecked against the captured intent.
            List<int> intentChapterIds = intents
                .Select(intent => intent.ChapterId)
                .Distinct()
                .ToList();
            List<Chapter> loadedChapters = await commitContext
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.OtherTitles)
                .Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .Where(c => intentChapterIds.Contains(c.Id))
                .ToListAsync(ct);
            var chaptersById = new Dictionary<int, Chapter>(loadedChapters.Count);
            foreach (Chapter loaded in loadedChapters)
            {
                chaptersById[loaded.Id] = loaded;
            }

            bool changed = false;
            foreach (MissingChapterIntent intent in intents.OrderBy(i => i.ChapterId))
            {
                ct.ThrowIfCancellationRequested();
                OriginalArchiveIndex? currentIndex = epoch.CurrentIndex;
                if (currentIndex is null)
                {
                    epoch.Poison();
                    logger.LogWarning(
                        "Stopping missing chapter commit for library {LibraryName} because the mutation epoch original archive index is unavailable; preserving the remaining chapter rows and upscaled archives.",
                        library.Name
                    );
                    break;
                }

                if (!chaptersById.TryGetValue(intent.ChapterId, out Chapter? chapter))
                {
                    continue;
                }

                int rowMangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
                int rowLibraryId =
                    chapter.Manga?.LibraryId != 0
                        ? chapter.Manga?.LibraryId ?? 0
                        : chapter.Manga?.Library?.Id ?? 0;
                if (
                    rowMangaId != intent.MangaId
                    || (rowLibraryId != 0 && library.Id != 0 && rowLibraryId != library.Id)
                    || !string.Equals(
                        chapter.RelativePath,
                        intent.RelativePath,
                        StringComparison.Ordinal
                    )
                    || !string.Equals(chapter.FileName, intent.FileName, StringComparison.Ordinal)
                    || chapter.IsUpscaled != intent.IsUpscaled
                )
                {
                    logger.LogWarning(
                        "Preserving chapter {chapterFileName} ({chapterId}) because its row changed after the missing observation (observed manga {ObservedManga}, path '{ObservedPath}', fileName '{ObservedFileName}', isUpscaled {ObservedUpscaled}); never removing from a stale observation.",
                        chapter.FileName,
                        chapter.Id,
                        intent.MangaId,
                        intent.RelativePath,
                        intent.FileName,
                        intent.IsUpscaled
                    );
                    continue;
                }

                if (chapter.Manga is null)
                {
                    logger.LogWarning(
                        "Preserving chapter {chapterFileName} ({chapterId}) because its manga navigation is unavailable during missing commit.",
                        chapter.FileName,
                        chapter.Id
                    );
                    continue;
                }

                if (
                    !currentIndex.TryBuildChapterEntryPaths(
                        rowMangaId,
                        chapter.RelativePath,
                        chapter.FileName,
                        out IReadOnlyList<string> expectedPaths
                    )
                    || expectedPaths.Count == 0
                )
                {
                    logger.LogWarning(
                        "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} because its expected original paths could not be built from the fresh original archive index.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                    continue;
                }

                bool preserved = false;
                foreach (string expectedPath in expectedPaths)
                {
                    if (
                        File.Exists(expectedPath)
                        || ArchiveFileSafety.IsExistingDirectoryEntryOrLink(expectedPath)
                        || ArchiveFileSafety.IsUnresolvableLinkEntry(expectedPath)
                    )
                    {
                        logger.LogWarning(
                            "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because expected original path '{ExpectedPath}' exists or is an unverifiable entry/link.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle,
                            expectedPath
                        );
                        preserved = true;
                        break;
                    }
                }

                if (preserved)
                {
                    continue;
                }

                var skipUpscaledPaths = new List<string>();
                if (chapter.IsUpscaled)
                {
                    try
                    {
                        string? upscaledFullPath = chapter.UpscaledFullPath;
                        if (!string.IsNullOrEmpty(upscaledFullPath))
                        {
                            skipUpscaledPaths.Add(upscaledFullPath);
                        }
                    }
                    catch
                    {
                        // Unexpressible upscaled path; absolute paths below still apply.
                    }
                }

                if (!string.IsNullOrEmpty(library.UpscaledLibraryPath))
                {
                    try
                    {
                        skipUpscaledPaths.Add(
                            Path.Combine(library.UpscaledLibraryPath, chapter.RelativePath)
                        );
                    }
                    catch
                    {
                        // Ignore unconstructable path.
                    }

                    if (
                        !string.IsNullOrEmpty(chapter.FileName)
                        && !string.IsNullOrEmpty(chapter.Manga.PrimaryTitle)
                    )
                    {
                        try
                        {
                            skipUpscaledPaths.Add(
                                Path.Combine(
                                    library.UpscaledLibraryPath,
                                    ChapterArchivePath.Relative(
                                        chapter.Manga.PrimaryTitle,
                                        chapter.FileName
                                    )
                                )
                            );
                        }
                        catch
                        {
                            // Ignore unconstructable path.
                        }
                    }
                }

                bool MatchesOwnUpscaled(string path) =>
                    skipUpscaledPaths.Any(skip => IsSameOrAliasPath(skip, path));

                var candidateNames = new HashSet<string>(StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(chapter.FileName))
                {
                    candidateNames.Add(chapter.FileName);
                }

                string relativeFileName = Path.GetFileName(chapter.RelativePath);
                if (!string.IsNullOrEmpty(relativeFileName))
                {
                    candidateNames.Add(relativeFileName);
                }

                List<string> mangaTitles = EnumerateMangaTitles(chapter.Manga).ToList();
                var seenCandidates = new HashSet<string>(
                    OperatingSystem.IsWindows()
                        ? StringComparer.OrdinalIgnoreCase
                        : StringComparer.Ordinal
                );
                foreach (string candidateName in candidateNames)
                {
                    if (preserved)
                    {
                        break;
                    }

                    foreach (string root in roots)
                    {
                        RootFilenameCandidateSnapshot snapshot = epoch.SearchRootFileName(
                            root,
                            candidateName
                        );
                        if (!snapshot.Complete)
                        {
                            logger.LogWarning(
                                snapshot.Error,
                                "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because the fresh filename map for root '{Root}' is incomplete.",
                                chapter.FileName,
                                chapter.Id,
                                chapter.Manga.PrimaryTitle,
                                root
                            );
                            preserved = true;
                            break;
                        }

                        foreach (string candidatePath in snapshot.Paths)
                        {
                            string candidateKey = PhysicalPathResolver.TryNormalizeFullPath(
                                candidatePath,
                                out string normalizedCandidate
                            )
                                ? normalizedCandidate
                                : candidatePath;
                            if (!seenCandidates.Add(candidateKey))
                            {
                                continue;
                            }

                            if (MatchesOwnUpscaled(candidatePath))
                            {
                                continue;
                            }

                            if (!File.Exists(candidatePath))
                            {
                                if (ArchiveFileSafety.IsUnresolvableLinkEntry(candidatePath))
                                {
                                    logger.LogWarning(
                                        "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because same-named original candidate '{CandidatePath}' is an unresolvable link entry.",
                                        chapter.FileName,
                                        chapter.Id,
                                        chapter.Manga.PrimaryTitle,
                                        candidatePath
                                    );
                                    preserved = true;
                                    break;
                                }

                                continue;
                            }

                            string candidateRelative;
                            try
                            {
                                candidateRelative = Path.GetRelativePath(
                                    library.NotUpscaledLibraryPath,
                                    candidatePath
                                );
                            }
                            catch (Exception ex)
                            {
                                logger.LogWarning(
                                    ex,
                                    "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because candidate '{CandidatePath}' could not be related to the library root.",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    candidatePath
                                );
                                preserved = true;
                                break;
                            }

                            CandidateOwnershipContext ownership = CreateCandidateOwnershipContext(
                                library,
                                chapter.Manga,
                                mangaTitles,
                                titleSnapshot,
                                currentIndex,
                                unverifiableReason: null
                            );
                            CandidateOwnershipResult ownershipResult =
                                await EvaluateCandidateOwnershipAsync(
                                    ownership,
                                    candidatePath,
                                    candidateRelative,
                                    chapter.Id
                                );
                            if (
                                ownershipResult.Rejection
                                == CandidateOwnershipRejection.IndexUnverifiable
                            )
                            {
                                logger.LogWarning(
                                    "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because candidate ownership of '{CandidatePath}' could not be verified ({Reason}).",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    candidatePath,
                                    ownershipResult.UnverifiableReason
                                );
                                preserved = true;
                                break;
                            }

                            if (
                                ownershipResult.Rejection
                                == CandidateOwnershipRejection.OtherChapterOriginal
                            )
                            {
                                // Only a candidate proven to be another chapter's indexed original
                                // may be ignored; every other ownership outcome (owned, not owned,
                                // conflicting or unknown/unreadable metadata) preserves this
                                // chapter and its upscaled archive, matching the Unverified policy.
                                continue;
                            }

                            if (ownershipResult.IsOwned)
                            {
                                logger.LogWarning(
                                    "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because an owned original archive remains or appeared at '{CandidatePath}'.",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    candidatePath
                                );
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because a same-named candidate '{CandidatePath}' could not be verified as another chapter's original (ownership: {Rejection}).",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    candidatePath,
                                    ownershipResult.Rejection
                                );
                            }

                            preserved = true;
                            break;
                        }

                        if (preserved)
                        {
                            break;
                        }
                    }
                }

                if (preserved)
                {
                    continue;
                }

                string? upscaledPathToDelete = null;
                if (chapter.IsUpscaled)
                {
                    try
                    {
                        string? upscaledFullPath = chapter.UpscaledFullPath;
                        if (
                            !string.IsNullOrEmpty(library.UpscaledLibraryPath)
                            && upscaledFullPath is not null
                            && File.Exists(upscaledFullPath)
                        )
                        {
                            ArchiveDecision deleteGuard = currentIndex.Evaluate(
                                upscaledFullPath,
                                chapter.Id,
                                operationTargetsOwnOriginal: false,
                                logger
                            );
                            if (deleteGuard.Action != ArchiveMutationDecision.Proceed)
                            {
                                logger.LogWarning(
                                    "Refusing to delete upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as the original archive or could not be verified distinct from it. Preserving it.",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    upscaledFullPath
                                );
                            }
                            else
                            {
                                upscaledPathToDelete = upscaledFullPath;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to determine whether upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} can be deleted. Preserving the upscaled archive.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle
                        );
                    }
                }

                TestHooks?.BeforeMissingChapterRowRemoval?.Invoke(chapter.Id);
                if (
                    !await EnsureRootAllowsMutationAsync(
                        library,
                        "missing chapter removal",
                        scanCache,
                        ct
                    )
                )
                {
                    logger.LogWarning(
                        "Refusing missing chapter removal for chapter {chapterFileName} ({chapterId}) of {seriesTitle} in library {LibraryName} because the library root mutation policy refused the removal at row-removal time. Preserving this and all remaining chapter rows and upscaled archives.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle,
                        library.Name
                    );
                    break;
                }

                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing. Removing.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );

                int removedChapterId = chapter.Id;
                int removedMangaId = rowMangaId;
                string seriesTitle = chapter.Manga.PrimaryTitle;
                epoch.Batch.MarkMutationStarting();
                commitContext.Remove(chapter);
                try
                {
                    await commitContext.SaveChangesAsync(ct);
                }
                catch (Exception ex)
                {
                    try
                    {
                        commitContext.Entry(chapter).State = EntityState.Unchanged;
                    }
                    catch
                    {
                        // Restoring tracker state is best effort; the persisted row is untouched.
                    }

                    epoch.Poison();
                    logger.LogError(
                        ex,
                        "Failed to remove chapter {chapterFileName} ({chapterId}) of {seriesTitle} from database. Preserving its upscaled archive.",
                        chapter.FileName,
                        chapter.Id,
                        seriesTitle
                    );
                    break;
                }

                chaptersById.Remove(removedChapterId);
                changed = true;
                if (!epoch.TryReplaceChapterEntries(removedChapterId, Array.Empty<string>()))
                {
                    epoch.Poison();
                }

                await PublishChapterOriginalIndexUpdateAsync(
                    commitContext,
                    library,
                    scanCache,
                    removedChapterId,
                    removedMangaId,
                    relativePath: null,
                    fileName: null,
                    ct
                );

                if (upscaledPathToDelete is not null)
                {
                    bool rootAllowed = await EnsureRootAllowsMutationAsync(
                        library,
                        "upscaled archive removal",
                        scanCache,
                        ct
                    );
                    bool deleted =
                        rootAllowed
                        && await DeleteArchiveWithEpochAsync(
                            upscaledPathToDelete,
                            library.UpscaledLibraryPath!,
                            library,
                            scanCache,
                            epoch,
                            removedChapterId,
                            operationTargetsOwnOriginal: false,
                            "upscaled archive removal",
                            ct
                        );
                    if (!deleted)
                    {
                        logger.LogWarning(
                            "Refusing to delete upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as the original archive or could not be verified safe to delete. Preserving it.",
                            chapter.FileName,
                            chapter.Id,
                            seriesTitle,
                            upscaledPathToDelete
                        );
                    }
                }
            }

            return changed;
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }
    }

    /// <summary>
    /// Checks for orphaned files in the library directories that don't have corresponding chapter entities.
    /// Creates missing chapter entities for valid chapter files found, properly handling original/upscaled file pairs.
    /// </summary>
    /// <param name="library">The library to check for orphaned files</param>
    /// <param name="progress">Progress reporter</param>
    /// <param name="baseProgressCount">Base count for progress reporting</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if any orphaned files were found and entities were created</returns>
    internal async Task<bool> CheckForOrphanedFiles(
        Library library,
        IProgress<IntegrityProgress> progress,
        int baseProgressCount,
        CancellationToken cancellationToken,
        Manga? targetManga = null,
        LibraryScanCache? scanCache = null
    )
    {
        progress.Report(
            new IntegrityProgress(
                baseProgressCount,
                baseProgressCount,
                "library",
                $"Checking for orphaned files in {library.Name}"
            )
        );

        LibraryScanCache orphanScanCache = scanCache
            ?? new LibraryScanCache { Counters = _counters };
        orphanScanCache.Counters ??= _counters;
        bool ownsOrphanScanCache = scanCache is null;
        try
        {
            SurfacePreservedSafetyArtifactsInLibraryRoots(
                library,
                targetManga is null
                    ? "orphan scan"
                    : $"orphan scan of '{targetManga.PrimaryTitle}'",
                cancellationToken,
                orphanScanCache
            );

            ArchiveDecision? rootDecision = await GetLibraryRootScanDecisionAsync(
                library,
                cancellationToken
            );
            if (rootDecision is { } rootFailure)
            {
                if (rootFailure.Action == ArchiveMutationDecision.Unavailable)
                {
                    logger.LogWarning(
                        "Skipping orphan scan for library {LibraryName} because a configured library root is unavailable (missing or inaccessible): {Reason}. Preserving all files and rows.",
                        library.Name,
                        rootFailure.Reason
                    );
                }
                else
                {
                    logger.LogError(
                        "Refusing to scan for orphaned files in library {LibraryName} because its configured roots were refused: {Reason}",
                        library.Name,
                        rootFailure.Reason
                    );
                }

                return false;
            }

            if (string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath))
            {
                logger.LogWarning(
                    "Skipping orphan scan for library {LibraryName} because the not-upscaled library root is not configured or the directory is missing or inaccessible. Preserving all files and rows.",
                    library.Name
                );
                return false;
            }

            if (!Directory.Exists(library.NotUpscaledLibraryPath))
            {
                logger.LogWarning(
                    "Skipping orphan scan for library {LibraryName} because the not-upscaled library root '{Root}' is missing or inaccessible. Preserving all files and rows.",
                    library.Name,
                    library.NotUpscaledLibraryPath
                );
                return false;
            }

            bool anyChanges = false;

            await using ApplicationDbContext orphanContext =
                await dbContextFactory.CreateDbContextAsync(cancellationToken);

            // Collect all found chapters from both upscaled and non-upscaled paths
            var allFoundChapters = new List<(FoundChapter Chapter, bool IsFromUpscaledPath)>();

            // Check NotUpscaled library path
            if (Directory.Exists(library.NotUpscaledLibraryPath))
            {
                foreach (
                    FoundChapter foundChapter in await FindFoundChaptersSafeAsync(
                        library.NotUpscaledLibraryPath,
                        library,
                        cancellationToken
                    )
                )
                {
                    allFoundChapters.Add((foundChapter, false));
                }
            }

            // Check Upscaled library path if it exists
            if (
                !string.IsNullOrEmpty(library.UpscaledLibraryPath)
                && Directory.Exists(library.UpscaledLibraryPath)
            )
            {
                foreach (
                    FoundChapter foundChapter in await FindFoundChaptersSafeAsync(
                        library.UpscaledLibraryPath,
                        library,
                        cancellationToken
                    )
                )
                {
                    allFoundChapters.Add((foundChapter, true));
                }
            }

            List<Manga> libraryMangas = await GetLibraryGraphAsync(
                orphanContext,
                library,
                orphanScanCache,
                cancellationToken
            );

            Manga? scopedManga = null;
            if (targetManga != null)
            {
                scopedManga = libraryMangas.FirstOrDefault(m => m.Id == targetManga.Id);
                if (scopedManga == null)
                {
                    return false;
                }
            }

            OrphanScanSnapshot snapshot = await OrphanScanSnapshot.LoadAsync(
                orphanContext,
                library,
                libraryMangas,
                _counters,
                cancellationToken
            );

            // Group files by their canonical path (treating original and upscaled as variants of the same chapter)
            var chapterGroups = await GroupChaptersByCanonicalPath(
                allFoundChapters,
                library,
                snapshot,
                cancellationToken
            );

            // Process each chapter group
            foreach (var group in chapterGroups)
            {
                try
                {
                    anyChanges =
                        await ProcessOrphanedChapterGroupAsync(
                            orphanContext,
                            library,
                            group,
                            snapshot,
                            cancellationToken,
                            scopedManga,
                            orphanScanCache
                        ) || anyChanges;
                }
                catch (Exception ex)
                {
                    DetachUncertainTrackedChapters(orphanContext);
                    try
                    {
                        Manga? catchManga = null;
                        try
                        {
                            List<Manga> catchMatches = snapshot.ResolveAssociation(group);
                            catchManga = catchMatches.Count == 1 ? catchMatches[0] : null;
                        }
                        catch
                        {
                            catchManga = null;
                        }

                        await snapshot.RefreshChapterKeysAsync(
                            orphanContext,
                            library,
                            group.CanonicalRelativePath,
                            catchManga?.Id,
                            group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName,
                            cancellationToken
                        );
                    }
                    catch
                    {
                        snapshot.MarkDirty();
                    }

                    logger.LogError(
                        ex,
                        "Failed to process orphaned chapter group with canonical path '{CanonicalPath}'",
                        group.CanonicalRelativePath
                    );
                }
            }

            return anyChanges;
        }
        finally
        {
            // Callers or tests may invoke this method directly; release any epoch/gate it
            // acquired (and dispose a locally created cache) before returning.
            try
            {
                if (ownsOrphanScanCache)
                {
                    await orphanScanCache.DisposeAsync();
                }
                else
                {
                    await orphanScanCache.ReleaseMutationEpochsAsync();
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "Failed to release the orphan scan mutation epoch for library {LibraryName}.",
                    library.Name
                );
            }
        }
    }

    private sealed record ChapterSnapshot(
        int Id,
        int MangaId,
        string RelativePath,
        string FileName,
        bool IsUpscaled,
        int? UpscalerProfileId
    );

    private sealed class OrphanMangaAssociationIndex
    {
        private readonly List<Manga> _mangas;
        private readonly Dictionary<string, List<int>> _ordersByMetadataTitle = new(
            StringComparer.Ordinal
        );
        private readonly Dictionary<string, List<int>> _ordersByDirectorySegment = new(
            StringComparer.Ordinal
        );

        public OrphanMangaAssociationIndex(IReadOnlyList<Manga> libraryMangas)
        {
            _mangas = libraryMangas.ToList();
            for (int order = 0; order < _mangas.Count; order++)
            {
                foreach (string title in EnumerateMangaTitles(_mangas[order]))
                {
                    AddOrder(_ordersByMetadataTitle, title, order);
                    AddOrder(
                        _ordersByDirectorySegment,
                        PathEscaper.EscapeDirectoryName(title),
                        order
                    );
                    AddOrder(_ordersByDirectorySegment, title, order);
                }
            }
        }

        private static void AddOrder(Dictionary<string, List<int>> map, string key, int order)
        {
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            if (!map.TryGetValue(key, out List<int>? orders))
            {
                orders = [];
                map.Add(key, orders);
            }

            if (!orders.Contains(order))
            {
                orders.Add(order);
            }
        }

        public List<Manga> Resolve(ChapterGroup group)
        {
            var matchedOrders = new HashSet<int>();
            void AddMatches(Dictionary<string, List<int>> map, string? key)
            {
                if (!string.IsNullOrEmpty(key) && map.TryGetValue(key, out List<int>? orders))
                {
                    foreach (int order in orders)
                    {
                        matchedOrders.Add(order);
                    }
                }
            }

            AddMatches(_ordersByMetadataTitle, group.OriginalChapter?.Metadata.Series);
            AddMatches(_ordersByMetadataTitle, group.UpscaledChapter?.Metadata.Series);
            string? firstDirectorySegment = LibraryIntegrityFileOperations.GetFirstDirectorySegment(
                group.CanonicalRelativePath
            );
            AddMatches(_ordersByDirectorySegment, firstDirectorySegment);
            return matchedOrders.OrderBy(order => order).Select(order => _mangas[order]).ToList();
        }
    }

    private sealed class OrphanScanSnapshot
    {
        private readonly OrphanMangaAssociationIndex _associationIndex;
        private readonly Dictionary<int, Manga> _mangasById;
        private readonly IntegrityCounters _counters;
        private Dictionary<int, ChapterSnapshot> _byId = new();
        private Dictionary<string, List<ChapterSnapshot>> _byRelativePath = new(
            StringComparer.Ordinal
        );
        private Dictionary<(int MangaId, string FileName), List<ChapterSnapshot>> _byMangaFileName =
            new();

        private OrphanScanSnapshot(
            IReadOnlyList<Manga> libraryMangas,
            List<ChapterSnapshot> chapters,
            IntegrityCounters counters
        )
        {
            _associationIndex = new OrphanMangaAssociationIndex(libraryMangas);
            _mangasById = libraryMangas
                .GroupBy(manga => manga.Id)
                .ToDictionary(group => group.Key, group => group.First());
            _counters = counters;
            ApplyRows(chapters);
        }

        public bool Dirty { get; private set; }

        public static async Task<OrphanScanSnapshot> LoadAsync(
            ApplicationDbContext context,
            Library library,
            IReadOnlyList<Manga> libraryMangas,
            IntegrityCounters counters,
            CancellationToken cancellationToken
        )
        {
            List<ChapterSnapshot> chapters = await LoadChapterSnapshotsAsync(
                context,
                library,
                cancellationToken
            );
            counters.IncrementOrphanSnapshotFullReload();
            counters.AddOrphanSnapshotRowsLoaded(chapters.Count);
            return new OrphanScanSnapshot(libraryMangas, chapters, counters);
        }

        private static async Task<List<ChapterSnapshot>> LoadChapterSnapshotsAsync(
            ApplicationDbContext context,
            Library library,
            CancellationToken cancellationToken
        )
        {
            var rows = await context
                .Chapters.AsNoTracking()
                .Where(c => c.Manga.LibraryId == library.Id)
                .Select(c => new
                {
                    c.Id,
                    c.MangaId,
                    c.RelativePath,
                    c.FileName,
                    c.IsUpscaled,
                    c.UpscalerProfileId,
                })
                .ToListAsync(cancellationToken);
            return rows.Select(row => new ChapterSnapshot(
                    row.Id,
                    row.MangaId,
                    row.RelativePath,
                    row.FileName,
                    row.IsUpscaled,
                    row.UpscalerProfileId
                ))
                .ToList();
        }

        public async Task EnsureFreshAsync(
            ApplicationDbContext context,
            Library library,
            CancellationToken cancellationToken
        )
        {
            if (!Dirty)
            {
                return;
            }

            List<ChapterSnapshot> chapters = await LoadChapterSnapshotsAsync(
                context,
                library,
                cancellationToken
            );
            _counters.IncrementOrphanSnapshotFullReload();
            _counters.AddOrphanSnapshotRowsLoaded(chapters.Count);
            ApplyRows(chapters);
            Dirty = false;
        }

        public void MarkDirty() => Dirty = true;

        /// <summary>
        /// Applies rows fetched by a targeted relative-path query to the snapshot delta: stale
        /// entries under the queried path that the fresh rows no longer contain are removed and
        /// every fresh row is upserted.
        /// </summary>
        public void ApplyTargetedRelativePathRefresh(
            string relativePath,
            IReadOnlyList<ChapterSnapshot> freshRows
        )
        {
            _counters.IncrementOrphanSnapshotTargetedRefresh();
            _counters.AddOrphanSnapshotRowsLoaded(freshRows.Count);
            ReplaceRelativePathBucket(relativePath, freshRows);
        }

        /// <summary>
        /// Applies rows fetched by a targeted manga/file-name query to the snapshot delta.
        /// </summary>
        public void ApplyTargetedMangaFileNameRefresh(
            int mangaId,
            string fileName,
            IReadOnlyList<ChapterSnapshot> freshRows
        )
        {
            _counters.IncrementOrphanSnapshotTargetedRefresh();
            _counters.AddOrphanSnapshotRowsLoaded(freshRows.Count);
            ReplaceMangaFileNameBucket(mangaId, fileName, freshRows);
        }

        public void RemoveChapter(int chapterId)
        {
            if (_byId.Remove(chapterId, out ChapterSnapshot? existing))
            {
                RemoveFromMaps(existing);
            }
        }

        /// <summary>
        /// Refreshes one chapter row by id with a single targeted query and applies the result to
        /// the delta (removing the entry when the row no longer exists in this library).
        /// </summary>
        public async Task RefreshChapterByIdAsync(
            ApplicationDbContext context,
            Library library,
            int chapterId,
            CancellationToken cancellationToken
        )
        {
            _counters.IncrementOrphanSnapshotTargetedRefresh();
            var rows = await context
                .Chapters.AsNoTracking()
                .Where(c => c.Id == chapterId && c.Manga.LibraryId == library.Id)
                .Select(c => new
                {
                    c.Id,
                    c.MangaId,
                    c.RelativePath,
                    c.FileName,
                    c.IsUpscaled,
                    c.UpscalerProfileId,
                })
                .ToListAsync(cancellationToken);
            _counters.AddOrphanSnapshotRowsLoaded(rows.Count);
            if (rows.Count == 0)
            {
                RemoveChapter(chapterId);
                return;
            }

            foreach (var row in rows)
            {
                Upsert(
                    new ChapterSnapshot(
                        row.Id,
                        row.MangaId,
                        row.RelativePath,
                        row.FileName,
                        row.IsUpscaled,
                        row.UpscalerProfileId
                    )
                );
            }
        }

        /// <summary>
        /// Runs targeted fresh queries for the group's chapter keys (canonical relative path and
        /// when known the manga/file-name key) and applies the returned rows to the delta.
        /// </summary>
        public async Task RefreshChapterKeysAsync(
            ApplicationDbContext context,
            Library library,
            string relativePath,
            int? mangaId,
            string? fileName,
            CancellationToken cancellationToken
        )
        {
            List<ChapterSnapshot> freshExact = await QueryByRelativePathAsync(
                context,
                library,
                relativePath,
                cancellationToken
            );
            ApplyTargetedRelativePathRefresh(relativePath, freshExact);

            if (!string.IsNullOrEmpty(fileName) && mangaId is int scopedMangaId)
            {
                List<ChapterSnapshot> freshFileName = await QueryByMangaFileNameAsync(
                    context,
                    library,
                    scopedMangaId,
                    fileName,
                    cancellationToken
                );
                ApplyTargetedMangaFileNameRefresh(scopedMangaId, fileName, freshFileName);
            }
        }

        private static async Task<List<ChapterSnapshot>> QueryByRelativePathAsync(
            ApplicationDbContext context,
            Library library,
            string relativePath,
            CancellationToken cancellationToken
        )
        {
            var rows = await context
                .Chapters.AsNoTracking()
                .Where(c => c.Manga.LibraryId == library.Id && c.RelativePath == relativePath)
                .Select(c => new
                {
                    c.Id,
                    c.MangaId,
                    c.RelativePath,
                    c.FileName,
                    c.IsUpscaled,
                    c.UpscalerProfileId,
                })
                .ToListAsync(cancellationToken);
            return rows.Select(row => new ChapterSnapshot(
                    row.Id,
                    row.MangaId,
                    row.RelativePath,
                    row.FileName,
                    row.IsUpscaled,
                    row.UpscalerProfileId
                ))
                .ToList();
        }

        private static async Task<List<ChapterSnapshot>> QueryByMangaFileNameAsync(
            ApplicationDbContext context,
            Library library,
            int mangaId,
            string fileName,
            CancellationToken cancellationToken
        )
        {
            var rows = await context
                .Chapters.AsNoTracking()
                .Where(c =>
                    c.Manga.LibraryId == library.Id
                    && c.MangaId == mangaId
                    && c.FileName == fileName
                )
                .Select(c => new
                {
                    c.Id,
                    c.MangaId,
                    c.RelativePath,
                    c.FileName,
                    c.IsUpscaled,
                    c.UpscalerProfileId,
                })
                .ToListAsync(cancellationToken);
            return rows.Select(row => new ChapterSnapshot(
                    row.Id,
                    row.MangaId,
                    row.RelativePath,
                    row.FileName,
                    row.IsUpscaled,
                    row.UpscalerProfileId
                ))
                .ToList();
        }

        private void ReplaceRelativePathBucket(
            string relativePath,
            IReadOnlyList<ChapterSnapshot> freshRows
        )
        {
            if (
                _byRelativePath.TryGetValue(relativePath, out List<ChapterSnapshot>? existing)
                && existing.Count > 0
            )
            {
                HashSet<int> freshIds = freshRows.Select(row => row.Id).ToHashSet();
                foreach (ChapterSnapshot snapshot in existing.ToArray())
                {
                    if (!freshIds.Contains(snapshot.Id))
                    {
                        RemoveChapter(snapshot.Id);
                    }
                }
            }

            foreach (ChapterSnapshot row in freshRows)
            {
                Upsert(row);
            }
        }

        private void ReplaceMangaFileNameBucket(
            int mangaId,
            string fileName,
            IReadOnlyList<ChapterSnapshot> freshRows
        )
        {
            if (
                _byMangaFileName.TryGetValue(
                    (mangaId, fileName),
                    out List<ChapterSnapshot>? existing
                )
                && existing.Count > 0
            )
            {
                HashSet<int> freshIds = freshRows.Select(row => row.Id).ToHashSet();
                foreach (ChapterSnapshot snapshot in existing.ToArray())
                {
                    if (!freshIds.Contains(snapshot.Id))
                    {
                        RemoveChapter(snapshot.Id);
                    }
                }
            }

            foreach (ChapterSnapshot row in freshRows)
            {
                Upsert(row);
            }
        }

        public Manga? FindManga(int mangaId) =>
            _mangasById.TryGetValue(mangaId, out Manga? manga) ? manga : null;

        public List<Manga> ResolveAssociation(ChapterGroup group) =>
            _associationIndex.Resolve(group);

        public OrphanChapterLookup FindExistingChapter(
            ChapterGroup group,
            Manga? associatedManga,
            string? groupFileName
        )
        {
            IReadOnlyList<ChapterSnapshot> exactMatches = _byRelativePath.TryGetValue(
                group.CanonicalRelativePath,
                out var exactList
            )
                ? exactList
                : [];
            if (exactMatches.Count > 1)
            {
                return new OrphanChapterLookup { Ambiguous = true };
            }

            ChapterSnapshot? exactChapter = exactMatches.Count == 1 ? exactMatches[0] : null;
            if (
                exactChapter != null
                && associatedManga != null
                && exactChapter.MangaId != associatedManga.Id
            )
            {
                return new OrphanChapterLookup { Ambiguous = true };
            }

            Manga? lookupManga = associatedManga
                ?? (exactChapter != null ? FindManga(exactChapter.MangaId) : null);

            List<ChapterSnapshot> scopedMatches = [];
            if (!string.IsNullOrEmpty(groupFileName))
            {
                int? scopedMangaId = associatedManga?.Id ?? exactChapter?.MangaId;
                if (
                    scopedMangaId is int mangaId
                    && _byMangaFileName.TryGetValue((mangaId, groupFileName), out var fileMatches)
                )
                {
                    scopedMatches = fileMatches;
                }
            }

            int fileNameMatchCount = scopedMatches.Count;
            ChapterSnapshot? fileNameMatch = fileNameMatchCount > 0 ? scopedMatches[0] : null;
            if (exactChapter != null)
            {
                return new OrphanChapterLookup
                {
                    Snapshot = exactChapter,
                    ExactPathMatch = true,
                    Manga = lookupManga,
                    UniqueFileNameMatch = fileNameMatchCount == 1,
                };
            }

            if (associatedManga != null)
            {
                if (fileNameMatchCount > 1)
                {
                    return new OrphanChapterLookup { Ambiguous = true };
                }

                if (fileNameMatchCount == 1 && fileNameMatch != null)
                {
                    return new OrphanChapterLookup
                    {
                        Snapshot = fileNameMatch,
                        ExactPathMatch = false,
                        Manga = associatedManga,
                        UniqueFileNameMatch = true,
                    };
                }
            }

            return new OrphanChapterLookup { Manga = lookupManga };
        }

        public ChapterSnapshot? FindSingleExactChapter(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
            {
                return null;
            }

            return _byRelativePath.TryGetValue(relativePath, out var matches) && matches.Count == 1
                ? matches[0]
                : null;
        }

        public void Upsert(ChapterSnapshot chapter)
        {
            if (_byId.TryGetValue(chapter.Id, out ChapterSnapshot? existing))
            {
                RemoveFromMaps(existing);
            }

            _byId[chapter.Id] = chapter;
            AddToMaps(chapter);
        }

        private void ApplyRows(List<ChapterSnapshot> chapters)
        {
            _byId = new Dictionary<int, ChapterSnapshot>(chapters.Count);
            _byRelativePath = new Dictionary<string, List<ChapterSnapshot>>(StringComparer.Ordinal);
            _byMangaFileName =
                new Dictionary<(int MangaId, string FileName), List<ChapterSnapshot>>();
            foreach (ChapterSnapshot chapter in chapters)
            {
                _byId[chapter.Id] = chapter;
                AddToMaps(chapter);
            }
        }

        private void AddToMaps(ChapterSnapshot chapter)
        {
            if (!_byRelativePath.TryGetValue(chapter.RelativePath, out var pathList))
            {
                pathList = [];
                _byRelativePath.Add(chapter.RelativePath, pathList);
            }

            pathList.Add(chapter);

            (int MangaId, string FileName) fileNameKey = (chapter.MangaId, chapter.FileName);
            if (!_byMangaFileName.TryGetValue(fileNameKey, out var fileNameList))
            {
                fileNameList = [];
                _byMangaFileName.Add(fileNameKey, fileNameList);
            }

            fileNameList.Add(chapter);
        }

        private void RemoveFromMaps(ChapterSnapshot chapter)
        {
            if (_byRelativePath.TryGetValue(chapter.RelativePath, out var pathList))
            {
                pathList.RemoveAll(existing => existing.Id == chapter.Id);
                if (pathList.Count == 0)
                {
                    _byRelativePath.Remove(chapter.RelativePath);
                }
            }

            (int MangaId, string FileName) fileNameKey = (chapter.MangaId, chapter.FileName);
            if (_byMangaFileName.TryGetValue(fileNameKey, out var fileNameList))
            {
                fileNameList.RemoveAll(existing => existing.Id == chapter.Id);
                if (fileNameList.Count == 0)
                {
                    _byMangaFileName.Remove(fileNameKey);
                }
            }
        }
    }

    private async Task<List<FoundChapter>> FindFoundChaptersSafeAsync(
        string rootPath,
        Library library,
        CancellationToken cancellationToken
    )
    {
        var found = new List<FoundChapter>();
        try
        {
            IAsyncEnumerable<FoundChapter>? foundChapters =
                chapterRecognitionService.FindAllChaptersAt(rootPath, null, cancellationToken);
            if (foundChapters is null)
            {
                return found;
            }

            await foreach (FoundChapter foundChapter in foundChapters)
            {
                if (IsSafetyArtifactRelativePath(foundChapter.RelativePath))
                {
                    continue;
                }

                found.Add(foundChapter);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error checking for orphaned files in path {LibraryPath} for library {LibraryName}",
                rootPath,
                library.Name
            );
        }

        return found;
    }

    private static bool IsSafetyArtifactRelativePath(string relativePath) =>
        relativePath
            .Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries
            )
            .Any(segment =>
                segment.StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal)
                || TempSiblingPath.IsReplacementName(segment)
            );

    private async Task EnsureDeferredUpscalerProfileDetectedAsync(
        Library library,
        ChapterGroup group,
        CancellationToken cancellationToken
    )
    {
        if (
            !group.DeferUpscalerProfileDetection
            || group.UpscaledChapter is null
            || string.IsNullOrEmpty(library.UpscaledLibraryPath)
        )
        {
            return;
        }

        string fullPath = Path.Combine(
            library.UpscaledLibraryPath,
            group.UpscaledChapter.RelativePath
        );
        var (_, upscalerProfile) = await chapterProcessingService.DetectUpscaledFileAsync(
            fullPath,
            group.UpscaledChapter.RelativePath,
            cancellationToken
        );
        group.UpscalerProfileDto = upscalerProfile;
    }

    private async Task<bool> ProcessOrphanedChapterGroupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        OrphanScanSnapshot snapshot,
        CancellationToken cancellationToken,
        Manga? targetManga = null,
        LibraryScanCache? scanCache = null
    )
    {
        await snapshot.EnsureFreshAsync(context, library, cancellationToken);
        List<Manga> matches = snapshot.ResolveAssociation(group);
        if (matches.Count > 1)
        {
            logger.LogWarning(
                "Orphaned chapter group '{CanonicalPath}' (file '{FileName}') matches multiple manga series ({Matches}). Leaving everything untouched.",
                group.CanonicalRelativePath,
                group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName,
                string.Join(", ", matches.Select(m => $"{m.PrimaryTitle} (#{m.Id})"))
            );
            return false;
        }

        string? groupFileName = group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName;
        Manga? associatedManga;
        if (targetManga != null)
        {
            if (matches.Count == 0 || matches[0].Id != targetManga.Id)
            {
                if (matches.Count == 0)
                {
                    logger.LogWarning(
                        "Orphaned chapter group '{CanonicalPath}' (file '{FileName}') could not be unambiguously associated with manga '{SeriesTitle}'. Leaving it untouched.",
                        group.CanonicalRelativePath,
                        groupFileName,
                        targetManga.PrimaryTitle
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Orphaned chapter group '{CanonicalPath}' (file '{FileName}') belongs to manga '{MatchedSeries}' rather than '{SeriesTitle}'. Leaving it untouched.",
                        group.CanonicalRelativePath,
                        groupFileName,
                        matches[0].PrimaryTitle,
                        targetManga.PrimaryTitle
                    );
                }

                return false;
            }

            associatedManga = matches[0];
        }
        else
        {
            associatedManga = matches.Count == 1 ? matches[0] : null;
        }

        OrphanChapterLookup lookup = snapshot.FindExistingChapter(
            group,
            associatedManga,
            groupFileName
        );
        if (lookup.Ambiguous)
        {
            logger.LogWarning(
                "Chapter lookup for orphaned chapter group '{CanonicalPath}' (file '{FileName}') was ambiguous. Leaving everything untouched.",
                group.CanonicalRelativePath,
                groupFileName
            );
            return false;
        }

        if (lookup.Snapshot != null)
        {
            ChapterSnapshot candidateSnapshot = lookup.Snapshot;
            Manga? resolvedManga = lookup.Manga ?? snapshot.FindManga(candidateSnapshot.MangaId);
            if (resolvedManga is null)
            {
                logger.LogWarning(
                    "Chapter lookup for orphaned chapter group '{CanonicalPath}' (file '{FileName}') could not resolve its manga. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName
                );
                return false;
            }

            if (targetManga != null && resolvedManga.Id != targetManga.Id)
            {
                logger.LogWarning(
                    "Chapter lookup for orphaned chapter group '{CanonicalPath}' (file '{FileName}') resolved to another manga ('{ResolvedSeries}') instead of '{SeriesTitle}'. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName,
                    resolvedManga.PrimaryTitle,
                    targetManga.PrimaryTitle
                );
                return false;
            }

            if (
                await IsHealthyExistingOrphanChapterFastPathAsync(
                    context,
                    library,
                    group,
                    candidateSnapshot,
                    resolvedManga,
                    lookup.UniqueFileNameMatch,
                    scanCache,
                    cancellationToken
                )
            )
            {
                return false;
            }

            // Healthy fast path did not apply: perform any deferred profile detection before the
            // slow-path reconciliation consumes group.UpscalerProfileDto.
            await EnsureDeferredUpscalerProfileDetectedAsync(library, group, cancellationToken);

            Chapter? trackedChapter = await context
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == candidateSnapshot.Id, cancellationToken);
            if (
                trackedChapter is null
                || !ChapterMatchesSnapshot(trackedChapter, candidateSnapshot)
            )
            {
                DetachTrackedChapterIfUncertain(context, trackedChapter);
                await snapshot.RefreshChapterByIdAsync(
                    context,
                    library,
                    candidateSnapshot.Id,
                    cancellationToken
                );
                await snapshot.RefreshChapterKeysAsync(
                    context,
                    library,
                    group.CanonicalRelativePath,
                    resolvedManga.Id,
                    groupFileName,
                    cancellationToken
                );
                logger.LogWarning(
                    "Skipping orphaned chapter group '{CanonicalPath}' (file '{FileName}') because the existing chapter row changed or disappeared before reconciliation. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName
                );
                return false;
            }

            SlowPathLookupCheck freshCheck = await VerifySlowPathChapterLookupAsync(
                context,
                library,
                group,
                lookup,
                snapshot,
                associatedManga,
                groupFileName,
                cancellationToken
            );
            if (freshCheck.StaleOrAmbiguous)
            {
                // VerifySlowPathChapterLookupAsync already applied the fresh rows it queried to
                // the snapshot delta; the group is skipped (fail closed) without a full reload.
                logger.LogWarning(
                    "Skipping orphaned chapter group '{CanonicalPath}' (file '{FileName}') because the chapter lookup changed or became ambiguous before mutation. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName
                );
                return false;
            }

            Manga? trackedManga = await context
                .MangaSeries.Include(m => m.OtherTitles)
                .Include(m => m.Library)
                .FirstOrDefaultAsync(m => m.Id == resolvedManga.Id, cancellationToken);
            if (trackedManga is null)
            {
                await snapshot.RefreshChapterKeysAsync(
                    context,
                    library,
                    group.CanonicalRelativePath,
                    resolvedManga.Id,
                    groupFileName,
                    cancellationToken
                );
                logger.LogWarning(
                    "Skipping orphaned chapter group '{CanonicalPath}' (file '{FileName}') because its manga row could not be tracked for mutation. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName
                );
                return false;
            }

            bool reconciled = await ReconcileExistingChapterForOrphanAsync(
                context,
                library,
                group,
                trackedChapter,
                trackedManga,
                freshCheck.UniqueFileNameMatch,
                associatedManga != null,
                scanCache,
                cancellationToken
            );
            await RememberReconciledChapterAsync(
                context,
                library,
                snapshot,
                trackedChapter,
                cancellationToken
            );

            return reconciled;
        }

        if (group.UpscaledChapter != null && group.OriginalChapter == null)
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' without matching original file. Skipping until original is found.",
                group.UpscaledChapter.FileName
            );
            return false;
        }

        if (group.OriginalChapter == null)
        {
            logger.LogWarning(
                "Chapter group with canonical path {CanonicalPath} has no chapters",
                group.CanonicalRelativePath
            );
            return false;
        }

        if (associatedManga == null)
        {
            logger.LogWarning(
                "Found orphaned original file '{FileName}' at '{RelativePath}' with series '{SeriesTitle}' that cannot be associated unambiguously with an existing manga in library '{LibraryName}'. Leaving it untouched and not creating a new series.",
                group.OriginalChapter.FileName,
                group.OriginalChapter.RelativePath,
                group.OriginalChapter.Metadata.Series,
                library.Name
            );
            return false;
        }

        SlowPathLookupCheck createCheck = await VerifySlowPathChapterLookupAsync(
            context,
            library,
            group,
            lookup,
            snapshot,
            associatedManga,
            groupFileName,
            cancellationToken
        );
        if (createCheck.StaleOrAmbiguous)
        {
            // VerifySlowPathChapterLookupAsync already applied the fresh rows it queried to the
            // snapshot delta; skip creation (fail closed) without a full reload.
            logger.LogWarning(
                "Skipping creation for orphaned chapter group '{CanonicalPath}' (file '{FileName}') because the chapter lookup changed or became ambiguous before creation. Leaving everything untouched.",
                group.CanonicalRelativePath,
                groupFileName
            );
            return false;
        }

        Manga? createManga = await context
            .MangaSeries.Include(m => m.OtherTitles)
            .Include(m => m.Library)
            .FirstOrDefaultAsync(m => m.Id == associatedManga.Id, cancellationToken);
        if (createManga is null)
        {
            await snapshot.RefreshChapterKeysAsync(
                context,
                library,
                group.CanonicalRelativePath,
                associatedManga.Id,
                groupFileName,
                cancellationToken
            );
            logger.LogWarning(
                "Skipping creation for orphaned chapter group '{CanonicalPath}' (file '{FileName}') because its manga row could not be tracked. Leaving everything untouched.",
                group.CanonicalRelativePath,
                groupFileName
            );
            return false;
        }

        OrphanChapterCreationOutcome creation =
            await CreateChapterEntityForOrphanedChapterGroupAsync(
                context,
                library,
                group,
                createManga,
                scanCache,
                snapshot,
                cancellationToken
            );
        if (creation == OrphanChapterCreationOutcome.DbMutationUncertain)
        {
            DetachUncertainTrackedChapters(context);
            await snapshot.RefreshChapterKeysAsync(
                context,
                library,
                group.CanonicalRelativePath,
                associatedManga.Id,
                groupFileName,
                cancellationToken
            );
        }

        return creation == OrphanChapterCreationOutcome.Created;
    }

    private static bool ChapterMatchesSnapshot(Chapter chapter, ChapterSnapshot snapshot) =>
        chapter.Id == snapshot.Id
        && chapter.MangaId == snapshot.MangaId
        && string.Equals(chapter.RelativePath, snapshot.RelativePath, StringComparison.Ordinal)
        && string.Equals(chapter.FileName, snapshot.FileName, StringComparison.Ordinal);

    private static bool SnapshotRowMatches(ChapterSnapshot expected, ChapterSnapshot actual) =>
        expected.Id == actual.Id
        && expected.MangaId == actual.MangaId
        && string.Equals(expected.RelativePath, actual.RelativePath, StringComparison.Ordinal)
        && string.Equals(expected.FileName, actual.FileName, StringComparison.Ordinal);

    private static ChapterSnapshot ToChapterSnapshot(Chapter chapter) =>
        new(
            chapter.Id,
            chapter.MangaId,
            chapter.RelativePath,
            chapter.FileName,
            chapter.IsUpscaled,
            chapter.UpscalerProfileId
        );

    private static void DetachTrackedChapterIfUncertain(
        ApplicationDbContext context,
        Chapter? chapter
    )
    {
        if (chapter is null)
        {
            return;
        }

        try
        {
            EntityState state = context.Entry(chapter).State;
            if (state is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                context.Entry(chapter).State = EntityState.Detached;
            }
        }
        catch
        {
            // Best effort; the caller refreshes the snapshot from fresh database rows.
        }
    }

    private static void DetachUncertainTrackedChapters(ApplicationDbContext context)
    {
        try
        {
            foreach (
                Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Chapter> entry in context
                    .ChangeTracker.Entries<Chapter>()
                    .ToList()
            )
            {
                if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                {
                    entry.State = EntityState.Detached;
                }
            }
        }
        catch
        {
            // Best effort; snapshot refresh and fail-closed checks still guard later groups.
        }
    }

    private static async Task RememberReconciledChapterAsync(
        ApplicationDbContext context,
        Library library,
        OrphanScanSnapshot snapshot,
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        try
        {
            EntityState state = context.Entry(chapter).State;
            if (state is EntityState.Unchanged or EntityState.Detached)
            {
                snapshot.Upsert(ToChapterSnapshot(chapter));
                return;
            }

            // Modified/Added/Deleted tracked state is uncertain: detach the entity so later
            // tracked queries and saves observe fresh database state, then refresh only this
            // chapter row instead of reloading the whole snapshot.
            context.Entry(chapter).State = EntityState.Detached;
            await snapshot.RefreshChapterByIdAsync(context, library, chapter.Id, cancellationToken);
        }
        catch
        {
            snapshot.MarkDirty();
        }
    }

    private async Task<SlowPathLookupCheck> VerifySlowPathChapterLookupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        OrphanChapterLookup lookup,
        OrphanScanSnapshot snapshot,
        Manga? associatedManga,
        string? groupFileName,
        CancellationToken cancellationToken
    )
    {
        var freshExactRows = await context
            .Chapters.AsNoTracking()
            .Where(c =>
                c.Manga.LibraryId == library.Id && c.RelativePath == group.CanonicalRelativePath
            )
            .Select(c => new
            {
                c.Id,
                c.MangaId,
                c.RelativePath,
                c.FileName,
                c.IsUpscaled,
                c.UpscalerProfileId,
            })
            .ToListAsync(cancellationToken);
        List<ChapterSnapshot> freshExact = freshExactRows
            .Select(row => new ChapterSnapshot(
                row.Id,
                row.MangaId,
                row.RelativePath,
                row.FileName,
                row.IsUpscaled,
                row.UpscalerProfileId
            ))
            .ToList();
        snapshot.ApplyTargetedRelativePathRefresh(group.CanonicalRelativePath, freshExact);
        if (freshExact.Count > 1)
        {
            return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
        }

        ChapterSnapshot? freshExactSingle = freshExact.Count == 1 ? freshExact[0] : null;
        if (lookup.Snapshot != null && lookup.ExactPathMatch)
        {
            if (freshExactSingle is null || !SnapshotRowMatches(lookup.Snapshot, freshExactSingle))
            {
                return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
            }
        }
        else if (lookup.Snapshot != null)
        {
            if (freshExactSingle is not null || associatedManga is null)
            {
                return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
            }
        }
        else if (freshExactSingle is not null)
        {
            return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
        }

        int? scopedMangaId = associatedManga?.Id
            ?? freshExactSingle?.MangaId
            ?? lookup.Snapshot?.MangaId;
        List<ChapterSnapshot> freshFileNameMatches = [];
        if (!string.IsNullOrEmpty(groupFileName) && scopedMangaId is int scopedId)
        {
            var freshFileRows = await context
                .Chapters.AsNoTracking()
                .Where(c => c.MangaId == scopedId && c.FileName == groupFileName)
                .Select(c => new
                {
                    c.Id,
                    c.MangaId,
                    c.RelativePath,
                    c.FileName,
                    c.IsUpscaled,
                    c.UpscalerProfileId,
                })
                .ToListAsync(cancellationToken);
            freshFileNameMatches = freshFileRows
                .Select(row => new ChapterSnapshot(
                    row.Id,
                    row.MangaId,
                    row.RelativePath,
                    row.FileName,
                    row.IsUpscaled,
                    row.UpscalerProfileId
                ))
                .ToList();
            snapshot.ApplyTargetedMangaFileNameRefresh(
                scopedId,
                groupFileName!,
                freshFileNameMatches
            );
        }

        if (lookup.Snapshot != null && lookup.ExactPathMatch)
        {
            return new SlowPathLookupCheck(
                StaleOrAmbiguous: false,
                UniqueFileNameMatch: freshFileNameMatches.Count == 1
            );
        }

        if (lookup.Snapshot != null)
        {
            if (
                freshFileNameMatches.Count != 1
                || !SnapshotRowMatches(lookup.Snapshot, freshFileNameMatches[0])
            )
            {
                return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
            }

            return new SlowPathLookupCheck(StaleOrAmbiguous: false, UniqueFileNameMatch: true);
        }

        if (associatedManga != null && freshFileNameMatches.Count > 0)
        {
            return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
        }

        return new SlowPathLookupCheck(StaleOrAmbiguous: false, UniqueFileNameMatch: false);
    }

    private async Task<bool> IsHealthyExistingOrphanChapterFastPathAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        ChapterSnapshot snapshot,
        Manga manga,
        bool uniqueFileNameMatch,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (
                !string.Equals(
                    snapshot.RelativePath,
                    group.CanonicalRelativePath,
                    StringComparison.Ordinal
                )
            )
            {
                return false;
            }

            string computedCanonical = LibraryIntegrityFileOperations.ComputeCanonicalRelativePath(
                manga,
                snapshot.RelativePath,
                snapshot.FileName
            );
            if (!string.Equals(computedCanonical, snapshot.RelativePath, StringComparison.Ordinal))
            {
                return false;
            }

            string? groupFileName = group.OriginalChapter?.FileName
                ?? group.UpscaledChapter?.FileName;
            if (
                !uniqueFileNameMatch
                || string.IsNullOrEmpty(groupFileName)
                || !string.Equals(groupFileName, snapshot.FileName, StringComparison.Ordinal)
            )
            {
                return false;
            }

            if (group.OriginalChapter == null)
            {
                return false;
            }

            if (
                !string.Equals(
                    group.OriginalChapter.RelativePath,
                    snapshot.RelativePath,
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    group.OriginalChapter.FileName,
                    snapshot.FileName,
                    StringComparison.Ordinal
                )
            )
            {
                return false;
            }

            string notRoot = library.NotUpscaledLibraryPath;
            if (string.IsNullOrWhiteSpace(notRoot))
            {
                return false;
            }

            string originalPath = Path.Combine(notRoot, snapshot.RelativePath);
            if (
                !File.Exists(originalPath)
                || ArchiveFileSafety.IsUnresolvableLinkEntry(originalPath)
            )
            {
                return false;
            }

            if (group.SourcePath != null || group.RequiresFileMovement)
            {
                return false;
            }

            string? upscaledRoot = library.UpscaledLibraryPath;
            if (group.UpscaledChapter == null)
            {
                if (snapshot.IsUpscaled || group.UpscalerProfileDto != null)
                {
                    return false;
                }

                if (
                    !string.IsNullOrEmpty(upscaledRoot)
                    && File.Exists(Path.Combine(upscaledRoot, snapshot.RelativePath))
                )
                {
                    return false;
                }

                return true;
            }

            if (
                string.IsNullOrEmpty(upscaledRoot)
                || !snapshot.IsUpscaled
                || !string.Equals(
                    group.UpscaledChapter.RelativePath,
                    snapshot.RelativePath,
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    group.UpscaledChapter.FileName,
                    snapshot.FileName,
                    StringComparison.Ordinal
                )
                || (group.UpscalerProfileDto != null && snapshot.UpscalerProfileId == null)
            )
            {
                return false;
            }

            string canonicalUpscaledPath = Path.Combine(upscaledRoot, snapshot.RelativePath);
            if (!File.Exists(canonicalUpscaledPath))
            {
                return false;
            }

            string? orphanUpscaledSource = GetOrphanUpscaledSourcePath(library, group);
            if (
                !ArchiveFileSafety.PathsAreExactlyEqual(orphanUpscaledSource, canonicalUpscaledPath)
            )
            {
                return false;
            }

            if (
                await IsExistingChapterOriginalPathAsync(
                    context,
                    library,
                    snapshot.Id,
                    canonicalUpscaledPath,
                    cancellationToken,
                    scanCache
                )
            )
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Falling back to the full orphan reconciliation path for '{CanonicalPath}'.",
                group.CanonicalRelativePath
            );
            return false;
        }
    }

    private static IEnumerable<string> EnumerateMangaTitles(Manga manga)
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

    /// <summary>
    /// Returns true when <paramref name="candidatePath"/> is, or physically aliases, the original
    /// archive path of an existing chapter in the library (the chapter row's own path or its
    /// canonical title paths), using the shared original archive index. Such a file must never be
    /// verified, moved, adopted or deleted as an orphan upscale. Fails closed: empty/invalid paths,
    /// incomplete or stale indexes and evaluation errors all report true.
    /// </summary>
    private Task<bool> IsExistingChapterOriginalPathAsync(
        ApplicationDbContext context,
        Library library,
        Manga? manga,
        Chapter? chapter,
        string? candidatePath,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    ) =>
        IsExistingChapterOriginalPathAsync(
            context,
            library,
            chapter?.Id ?? 0,
            candidatePath,
            cancellationToken,
            scanCache
        );

    private async Task<bool> IsExistingChapterOriginalPathAsync(
        ApplicationDbContext context,
        Library library,
        int ownerChapterId,
        string? candidatePath,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        if (
            library is null
            || string.IsNullOrWhiteSpace(candidatePath)
            || string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
        )
        {
            return true;
        }

        try
        {
            OriginalArchiveIndex index = await GetOriginalArchiveIndexAsync(
                context,
                library,
                cancellationToken,
                scanCache
            );
            ArchiveDecision decision = index.Evaluate(
                candidatePath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                logger
            );
            return decision.Action != ArchiveMutationDecision.Proceed;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not verify whether '{CandidatePath}' is an existing chapter original path.",
                candidatePath
            );
            // Conservative: an unverifiable candidate must not be treated as a safe orphan upscale.
            return true;
        }
    }

    private async Task<string?> NeutralizeOrphanUpscaledSourceIfChapterOriginalAsync(
        ApplicationDbContext context,
        Library library,
        Manga manga,
        Chapter chapter,
        string? orphanUpscaledSource,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        if (string.IsNullOrEmpty(orphanUpscaledSource))
        {
            return orphanUpscaledSource;
        }

        if (
            await IsExistingChapterOriginalPathAsync(
                context,
                library,
                manga,
                chapter,
                orphanUpscaledSource,
                cancellationToken,
                scanCache
            )
        )
        {
            logger.LogWarning(
                "Archive at existing chapter original path '{SourcePath}' was detected as upscaled; treating conservatively as the chapter's original; preserving it.",
                orphanUpscaledSource
            );
            return null;
        }

        return orphanUpscaledSource;
    }

    private async Task<bool> ReconcileExistingChapterForOrphanAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        Chapter chapter,
        Manga manga,
        bool uniqueFileNameMatch,
        bool associationConfident,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    )
    {
        string notRoot = library.NotUpscaledLibraryPath;
        string? upscaledRoot = library.UpscaledLibraryPath;
        IReadOnlyCollection<string> mangaTitles = await GetOwnedSeriesTitlesAsync(
            context,
            manga,
            logger,
            cancellationToken,
            scanCache
        );
        string? groupFileName = group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName;
        string? orphanUpscaledSource = GetOrphanUpscaledSourcePath(library, group);
        orphanUpscaledSource = await NeutralizeOrphanUpscaledSourceIfChapterOriginalAsync(
            context,
            library,
            manga,
            chapter,
            orphanUpscaledSource,
            cancellationToken,
            scanCache
        );

        var (originalOutcome, originalChanged) = await ReconcileChapterOriginalFileAsync(
            context,
            library,
            manga,
            chapter,
            mangaTitles,
            group.OriginalChapter?.RelativePath,
            orphanUpscaledSource,
            groupFileName,
            uniqueFileNameMatch,
            associationConfident,
            scanCache,
            cancellationToken
        );
        if (
            originalOutcome == OriginalFileOutcome.Ambiguous
            || originalOutcome == OriginalFileOutcome.Unverified
        )
        {
            if (originalOutcome == OriginalFileOutcome.Ambiguous)
            {
                logger.LogWarning(
                    "Original file candidates for chapter '{FileName}' ({ChapterId}) in series '{SeriesTitle}' are ambiguous. Leaving the chapter and all files untouched.",
                    chapter.FileName,
                    chapter.Id,
                    manga.PrimaryTitle
                );
            }
            else
            {
                logger.LogWarning(
                    "Original file candidates for chapter '{FileName}' ({ChapterId}) in series '{SeriesTitle}' could not be verified as owned by this series. Leaving the chapter and all files untouched.",
                    chapter.FileName,
                    chapter.Id,
                    manga.PrimaryTitle
                );
            }

            return true;
        }

        // The chapter's row path may have changed during original reconciliation (for example from
        // an old title directory to the canonical path); re-check so the original is never treated
        // as an orphan upscale.
        orphanUpscaledSource = await NeutralizeOrphanUpscaledSourceIfChapterOriginalAsync(
            context,
            library,
            manga,
            chapter,
            orphanUpscaledSource,
            cancellationToken,
            scanCache
        );

        bool changed = originalChanged;

        string canonicalRelative = LibraryIntegrityFileOperations.ComputeCanonicalRelativePath(
            manga,
            chapter
        );
        if (!string.Equals(chapter.RelativePath, canonicalRelative, StringComparison.Ordinal))
        {
            string oldRowOriginalPath = Path.Combine(notRoot, chapter.RelativePath);
            string canonicalOriginalPath = Path.Combine(notRoot, canonicalRelative);
            bool IsExcludedUpscaledSource(string path) =>
                orphanUpscaledSource != null
                && ArchiveFileSafety.MayReferToSamePath(path, orphanUpscaledSource)
                && !ArchiveFileSafety.MayReferToSamePath(path, oldRowOriginalPath)
                && !(
                    File.Exists(canonicalOriginalPath)
                    && ArchiveFileSafety.MayReferToSamePath(path, canonicalOriginalPath)
                );
            bool oldRowHasOriginal =
                File.Exists(oldRowOriginalPath) && !IsExcludedUpscaledSource(oldRowOriginalPath);
            bool canonicalOriginalExists =
                File.Exists(canonicalOriginalPath)
                && !IsExcludedUpscaledSource(canonicalOriginalPath);
            bool orphanRebindAllowed = false;
            LibraryScanCache.LibraryMutationCommitEpoch? orphanRebindEpoch = null;
            if (
                originalOutcome == OriginalFileOutcome.Ok
                && canonicalOriginalExists
                && !oldRowHasOriginal
            )
            {
                (
                    OriginalArchiveIndex? rebindIndex,
                    LibraryScanCache.LibraryMutationCommitEpoch? rebindEpoch
                ) = await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
                if (rebindIndex is null || rebindEpoch is null)
                {
                    logger.LogWarning(
                        "Preserving chapter {chapterFileName} ({chapterId}) on its current path because a fresh complete original archive index under the library mutation gate is unavailable for orphan original canonical path rebind.",
                        chapter.FileName,
                        chapter.Id
                    );
                }
                else
                {
                    ActivateMutationBatchContext(rebindEpoch);
                    bool handOffToOuterScope = false;
                    try
                    {
                        orphanRebindAllowed = EvaluateOriginalGuard(
                            rebindIndex,
                            canonicalOriginalPath,
                            chapter.Id,
                            operationTargetsOwnOriginal: true,
                            "orphan original canonical path rebind"
                        );
                        if (orphanRebindAllowed)
                        {
                            string? movedConflict = rebindEpoch.FindMovedOriginalConflict(
                                canonicalOriginalPath,
                                rebindIndex,
                                chapter.Id,
                                operationTargetsOwnOriginal: true
                            );
                            if (movedConflict is not null)
                            {
                                logger.LogWarning(
                                    "Preserving archive during orphan original canonical path rebind: {Reason}.",
                                    movedConflict
                                );
                                orphanRebindAllowed = false;
                            }
                        }

                        if (orphanRebindAllowed)
                        {
                            orphanRebindEpoch = rebindEpoch;
                            handOffToOuterScope = true;
                        }
                    }
                    finally
                    {
                        if (!handOffToOuterScope)
                        {
                            await DisposeTransientEpochAsync(rebindEpoch);
                        }
                    }
                }
            }

            try
            {
                if (orphanRebindAllowed)
                {
                    string oldRelative = chapter.RelativePath;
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
                    changed = true;
                }
                else
                {
                    canonicalRelative = chapter.RelativePath;
                }
            }
            finally
            {
                await DisposeTransientEpochAsync(orphanRebindEpoch);
            }
        }

        if (!string.IsNullOrEmpty(upscaledRoot))
        {
            string canonicalUpscaledPath = Path.Combine(upscaledRoot, canonicalRelative);
            bool targetExists = File.Exists(canonicalUpscaledPath);
            bool orphanSourceExists =
                orphanUpscaledSource != null && File.Exists(orphanUpscaledSource);
            bool orphanSourceDiffers =
                orphanSourceExists
                && !ArchiveFileSafety.MayReferToSamePath(
                    orphanUpscaledSource!,
                    canonicalUpscaledPath
                );

            if (targetExists)
            {
                if (
                    orphanSourceExists
                    && !orphanSourceDiffers
                    && !string.Equals(
                        orphanUpscaledSource,
                        canonicalUpscaledPath,
                        StringComparison.Ordinal
                    )
                )
                {
                    logger.LogWarning(
                        "Orphaned upscaled file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) resolves to the same physical file as canonical upscale '{CanonicalPath}'. Treating them as a single file and preserving it.",
                        orphanUpscaledSource,
                        chapter.FileName,
                        chapter.Id,
                        canonicalUpscaledPath
                    );
                }

                bool identical = false;
                bool targetValid = false;
                if (orphanSourceDiffers)
                {
                    identical = LibraryIntegrityFileOperations.FilesAreByteIdentical(
                        orphanUpscaledSource!,
                        canonicalUpscaledPath
                    );
                    if (!identical || !chapter.IsUpscaled)
                    {
                        string originalForComparison = Path.Combine(
                            library.NotUpscaledLibraryPath,
                            chapter.RelativePath
                        );
                        targetValid = await PagesEqualSafeAsync(
                            originalForComparison,
                            canonicalUpscaledPath
                        );
                    }
                }
                else if (!chapter.IsUpscaled)
                {
                    // The only upscaled file is the canonical target itself; verify it against
                    // the original before marking the chapter upscaled.
                    string originalForComparison = Path.Combine(
                        library.NotUpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    targetValid = await PagesEqualSafeAsync(
                        originalForComparison,
                        canonicalUpscaledPath
                    );
                }

                if (chapter.IsUpscaled)
                {
                    if (orphanSourceDiffers)
                    {
                        // Deleting a duplicate archive requires byte-for-byte identity with the
                        // preserved canonical target; page-name equality alone authorizes a move,
                        // never a delete.
                        if (associationConfident && identical)
                        {
                            if (
                                await TryDeleteDuplicateFileGuardedAsync(
                                    orphanUpscaledSource!,
                                    canonicalUpscaledPath,
                                    context,
                                    library,
                                    scanCache,
                                    chapter.Id,
                                    sourceTargetsOwnOriginal: false,
                                    preservedTargetTargetsOwnOriginal: false,
                                    "duplicate upscaled archive cleanup",
                                    cancellationToken
                                )
                            )
                            {
                                logger.LogInformation(
                                    "Deleted stale duplicate upscaled orphan file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) because the canonical upscale exists at '{CanonicalPath}' and the files are byte-identical.",
                                    orphanUpscaledSource,
                                    chapter.FileName,
                                    chapter.Id,
                                    canonicalUpscaledPath
                                );
                                changed = true;
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Could not delete stale duplicate upscaled orphan file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) while canonical upscale '{CanonicalPath}' exists. Preserving both files.",
                                    orphanUpscaledSource,
                                    chapter.FileName,
                                    chapter.Id,
                                    canonicalUpscaledPath
                                );
                            }
                        }
                        else if (!identical)
                        {
                            logger.LogWarning(
                                "Preserving both upscaled archives for chapter '{FileName}' ({ChapterId}): orphan source '{SourcePath}' differs byte-wise from canonical target '{CanonicalPath}' (page comparison: {TargetValid}). Deleting a duplicate requires byte-identical content.",
                                chapter.FileName,
                                chapter.Id,
                                orphanUpscaledSource,
                                canonicalUpscaledPath,
                                targetValid
                            );
                        }
                        else
                        {
                            logger.LogWarning(
                                "Preserving orphaned upscaled source '{SourcePath}' because its series association is not unambiguous.",
                                orphanUpscaledSource
                            );
                        }
                    }

                    if (group.UpscalerProfileDto != null && chapter.UpscalerProfileId == null)
                    {
                        await ApplyProfileFromDtoWithChapterServiceAsync(
                            chapter,
                            group.UpscalerProfileDto,
                            cancellationToken
                        );
                        if (chapter.UpscalerProfileId != null)
                        {
                            changed = true;
                        }
                    }
                }
                else
                {
                    if (!targetValid)
                    {
                        logger.LogWarning(
                            "Canonical upscaled archive '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive (orphan source: '{SourcePath}'). Preserving files untouched and not adopting the canonical target.",
                            canonicalUpscaledPath,
                            chapter.FileName,
                            chapter.Id,
                            orphanUpscaledSource
                        );
                    }
                    else
                    {
                        if (orphanSourceDiffers)
                        {
                            // Adopting a page-verified canonical target is safe, but deleting the
                            // source is only allowed when it is byte-identical to the target.
                            if (associationConfident && identical)
                            {
                                if (
                                    await TryDeleteDuplicateFileGuardedAsync(
                                        orphanUpscaledSource!,
                                        canonicalUpscaledPath,
                                        context,
                                        library,
                                        scanCache,
                                        chapter.Id,
                                        sourceTargetsOwnOriginal: false,
                                        preservedTargetTargetsOwnOriginal: false,
                                        "duplicate upscaled archive cleanup",
                                        cancellationToken
                                    )
                                )
                                {
                                    logger.LogInformation(
                                        "Deleted stale duplicate upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) because the files are byte-identical.",
                                        orphanUpscaledSource,
                                        canonicalUpscaledPath,
                                        chapter.FileName,
                                        chapter.Id
                                    );
                                    changed = true;
                                }
                                else
                                {
                                    logger.LogWarning(
                                        "Could not delete stale duplicate upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}). Preserving both files.",
                                        orphanUpscaledSource,
                                        canonicalUpscaledPath,
                                        chapter.FileName,
                                        chapter.Id
                                    );
                                }
                            }
                            else if (!identical)
                            {
                                logger.LogWarning(
                                    "Preserving upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) because the files are not byte-identical. Deleting a duplicate requires byte-identical content.",
                                    orphanUpscaledSource,
                                    canonicalUpscaledPath,
                                    chapter.FileName,
                                    chapter.Id
                                );
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Preserving upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' because its series association is not unambiguous.",
                                    orphanUpscaledSource,
                                    canonicalUpscaledPath
                                );
                            }
                        }

                        MetadataEnsureResult adoptionMetadata = await EnsureArchiveMetadataAsync(
                            canonicalUpscaledPath,
                            manga.PrimaryTitle,
                            context,
                            library,
                            scanCache,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            cancellationToken
                        );
                        if (!adoptionMetadata.IsSatisfied)
                        {
                            logger.LogWarning(
                                "Could not ensure metadata for canonical upscale '{CanonicalPath}' of chapter '{FileName}' ({ChapterId}): {Reason}. Preserving the archive, leaving IsUpscaled unchanged and reporting the chapter as needing attention.",
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id,
                                adoptionMetadata.Reason
                            );
                            changed = true;
                        }
                        else
                        {
                            if (
                                !string.Equals(
                                    chapter.RelativePath,
                                    canonicalRelative,
                                    StringComparison.Ordinal
                                )
                            )
                            {
                                string oldRelative = chapter.RelativePath;
                                chapter.RelativePath = canonicalRelative;
                                await RelocateUpscaledAfterOriginalPathChangeAsync(
                                    context,
                                    library,
                                    scanCache,
                                    chapter.Id,
                                    oldRelative,
                                    canonicalRelative,
                                    cancellationToken
                                );
                            }

                            chapter.IsUpscaled = true;
                            await ApplyProfileFromDtoWithChapterServiceAsync(
                                chapter,
                                group.UpscalerProfileDto,
                                cancellationToken
                            );
                            logger.LogInformation(
                                "Adopted canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}'.",
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id,
                                manga.PrimaryTitle
                            );
                            changed = true;
                        }
                    }
                }
            }
            else if (orphanSourceExists)
            {
                string originalForComparison = Path.Combine(
                    library.NotUpscaledLibraryPath,
                    chapter.RelativePath
                );
                bool sourceVerified = await PagesEqualSafeAsync(
                    originalForComparison,
                    orphanUpscaledSource!
                );
                if (!sourceVerified)
                {
                    logger.LogWarning(
                        "Orphaned upscale '{SourcePath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive '{OriginalPath}'. Leaving it untouched at its current path and leaving IsUpscaled unchanged.",
                        orphanUpscaledSource,
                        chapter.FileName,
                        chapter.Id,
                        originalForComparison
                    );
                }
                else
                {
                    bool moved = false;
                    if (
                        !ArchiveFileSafety.MayReferToSamePath(
                            orphanUpscaledSource!,
                            canonicalUpscaledPath
                        )
                    )
                    {
                        moved = await MoveUpscaledFileIntoLibraryAsync(
                            context,
                            library,
                            scanCache,
                            chapter.Id,
                            orphanUpscaledSource!,
                            canonicalRelative,
                            canonicalUpscaledPath,
                            cancellationToken
                        );
                        if (moved)
                        {
                            logger.LogInformation(
                                "Moved orphaned upscale '{SourcePath}' to canonical path '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}).",
                                orphanUpscaledSource,
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id
                            );
                            changed = true;
                        }
                        else
                        {
                            logger.LogWarning(
                                "Failed to move orphaned upscale '{SourcePath}' to canonical path '{CanonicalPath}'. Leaving it untouched.",
                                orphanUpscaledSource,
                                canonicalUpscaledPath
                            );
                        }
                    }

                    if (moved || File.Exists(canonicalUpscaledPath))
                    {
                        MetadataEnsureResult movedMetadata = await EnsureArchiveMetadataAsync(
                            canonicalUpscaledPath,
                            manga.PrimaryTitle,
                            context,
                            library,
                            scanCache,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            cancellationToken
                        );
                        if (!movedMetadata.IsSatisfied)
                        {
                            logger.LogWarning(
                                "Could not ensure metadata for moved upscale '{CanonicalPath}' of chapter '{FileName}' ({ChapterId}): {Reason}. Preserving the archive, leaving IsUpscaled unchanged and reporting the chapter as needing attention.",
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id,
                                movedMetadata.Reason
                            );
                            changed = true;
                        }
                        else
                        {
                            if (
                                !string.Equals(
                                    chapter.RelativePath,
                                    canonicalRelative,
                                    StringComparison.Ordinal
                                )
                            )
                            {
                                string oldRelative = chapter.RelativePath;
                                chapter.RelativePath = canonicalRelative;
                                await RelocateUpscaledAfterOriginalPathChangeAsync(
                                    context,
                                    library,
                                    scanCache,
                                    chapter.Id,
                                    oldRelative,
                                    canonicalRelative,
                                    cancellationToken
                                );
                            }

                            chapter.IsUpscaled = true;
                            await ApplyProfileFromDtoWithChapterServiceAsync(
                                chapter,
                                group.UpscalerProfileDto,
                                cancellationToken
                            );
                            logger.LogInformation(
                                "Adopted moved upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}'.",
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id,
                                manga.PrimaryTitle
                            );
                            changed = true;
                        }
                    }
                }
            }
        }

        if (changed)
        {
            (
                OriginalArchiveIndex? rowIndex,
                LibraryScanCache.LibraryMutationCommitEpoch? rowEpoch
            ) = await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
            if (rowIndex is null || rowEpoch is null)
            {
                logger.LogWarning(
                    "Preserving chapter {chapterFileName} ({chapterId}) row changes because a fresh complete original archive index under the library mutation gate is unavailable.",
                    chapter.FileName,
                    chapter.Id
                );
                return changed;
            }

            ActivateMutationBatchContext(rowEpoch);
            try
            {
                int changedChapterId = chapter.Id;
                int changedMangaId =
                    chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
                rowEpoch.Batch.MarkMutationStarting();
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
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
                    changedChapterId,
                    changedMangaId,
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

        return changed;
    }

    private static string? GetOrphanUpscaledSourcePath(Library library, ChapterGroup group)
    {
        if (group.UpscaledChapter == null)
        {
            return null;
        }

        if (group.SourcePath != null)
        {
            // A file detected as upscaled inside the not-upscaled root (upscaler.json or a
            // "_upscaled" path segment) lives at its actual physical location. Returning a guessed
            // upscaled-root path would hide that it is an original-root file from callers that
            // must protect existing chapter originals.
            bool sourceUnderNotUpscaledRoot = false;
            if (!string.IsNullOrEmpty(library.NotUpscaledLibraryPath))
            {
                try
                {
                    sourceUnderNotUpscaledRoot = ArchiveFileSafety.IsSameOrUnderDirectory(
                        group.SourcePath,
                        library.NotUpscaledLibraryPath
                    );
                }
                catch
                {
                    sourceUnderNotUpscaledRoot = false;
                }
            }

            if (group.RequiresFileMovement || sourceUnderNotUpscaledRoot)
            {
                return group.SourcePath;
            }
        }

        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            return group.SourcePath;
        }

        return Path.Combine(library.UpscaledLibraryPath, group.UpscaledChapter.RelativePath);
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
        TestHooks?.BeforeGuardedEmptyDirectoryCleanup?.Invoke(sourcePath);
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

    private async Task ApplyProfileFromDtoWithChapterServiceAsync(
        Chapter chapter,
        UpscalerProfileJsonDto? dto,
        CancellationToken cancellationToken
    )
    {
        if (dto == null)
        {
            return;
        }

        try
        {
            var upscalerProfile = await chapterProcessingService.FindOrCreateUpscalerProfileAsync(
                dto,
                cancellationToken
            );
            if (upscalerProfile != null)
            {
                chapter.UpscalerProfileId = upscalerProfile.Id;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not resolve upscaler profile '{ProfileName}' for chapter {chapterFileName} ({chapterId}).",
                dto.Name,
                chapter.FileName,
                chapter.Id
            );
        }
    }

    /// <summary>
    /// Groups found chapters by their canonical path, combining original and upscaled variants.
    /// Known healthy groups whose persisted snapshot already matches the found files skip archive
    /// detection/upscaler.json reads; all other groups use the existing detection logic.
    /// </summary>
    private async Task<List<ChapterGroup>> GroupChaptersByCanonicalPath(
        List<(FoundChapter Chapter, bool IsFromUpscaledPath)> allFoundChapters,
        Library library,
        OrphanScanSnapshot snapshot,
        CancellationToken cancellationToken
    )
    {
        var groupedEntries = new Dictionary<
            string,
            List<(FoundChapter Chapter, bool IsFromUpscaledPath)>
        >(StringComparer.Ordinal);
        var canonicalOrder = new List<string>();
        foreach (var found in allFoundChapters)
        {
            string canonicalPath = ChapterProcessingService.GetCanonicalPath(
                found.Chapter.RelativePath
            );
            if (!groupedEntries.TryGetValue(canonicalPath, out var entries))
            {
                entries = [];
                groupedEntries.Add(canonicalPath, entries);
                canonicalOrder.Add(canonicalPath);
            }

            entries.Add(found);
        }

        var groups = new List<ChapterGroup>(canonicalOrder.Count);
        foreach (string canonicalPath in canonicalOrder)
        {
            List<(FoundChapter Chapter, bool IsFromUpscaledPath)> entries = groupedEntries[
                canonicalPath
            ];
            var group = new ChapterGroup { CanonicalRelativePath = canonicalPath };
            ChapterSnapshot? knownSnapshot = snapshot.FindSingleExactChapter(canonicalPath);
            ChapterSnapshot? configuredSnapshot = null;
            if (
                TryConfigureKnownHealthyGroup(
                    group,
                    entries,
                    canonicalPath,
                    knownSnapshot,
                    out configuredSnapshot
                )
            )
            {
                if (
                    group.UpscaledChapter != null
                    && configuredSnapshot is { UpscalerProfileId: null }
                )
                {
                    // Intentional behavior change: a known healthy upscaled group whose row has no
                    // stored upscaler profile does not open the archive eagerly here for profile
                    // detection (`DetectUpscaledFileAsync` / `upscaler.json` probing). Profile
                    // detection is deferred until the slow path actually runs; archive enumeration
                    // and ComicInfo reads still happen in `FindAllChaptersAt` and metadata
                    // handling, so a healthy scan is not completely free of archive reads.
                    group.DeferUpscalerProfileDetection = true;
                }

                groups.Add(group);
                continue;
            }

            foreach (var (chapter, isFromUpscaledPath) in entries)
            {
                if (isFromUpscaledPath)
                {
                    group.UpscaledChapter = chapter;
                    // Try to extract upscaler profile from the upscaled file
                    string fullPath = Path.Combine(
                        library.UpscaledLibraryPath!,
                        chapter.RelativePath
                    );
                    var (_, upscalerProfile) =
                        await chapterProcessingService.DetectUpscaledFileAsync(
                            fullPath,
                            chapter.RelativePath,
                            cancellationToken
                        );
                    group.UpscalerProfileDto = upscalerProfile;
                }
                else
                {
                    // Use shared service to detect if this file is upscaled
                    string fullPath = Path.Combine(
                        library.NotUpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    var (isUpscaled, upscalerProfile) =
                        await chapterProcessingService.DetectUpscaledFileAsync(
                            fullPath,
                            chapter.RelativePath,
                            cancellationToken
                        );

                    if (isUpscaled)
                    {
                        // This is an upscaled file - it should be moved to upscaled folder if upscaler.json was found
                        group.UpscaledChapter = chapter;
                        group.UpscalerProfileDto = upscalerProfile;
                        group.RequiresFileMovement = upscalerProfile != null; // Only move files with upscaler.json
                        group.SourcePath = fullPath;
                    }
                    else
                    {
                        group.OriginalChapter = chapter;
                    }
                }
            }

            groups.Add(group);
        }

        return groups;
    }

    private static bool TryConfigureKnownHealthyGroup(
        ChapterGroup group,
        List<(FoundChapter Chapter, bool IsFromUpscaledPath)> entries,
        string canonicalPath,
        ChapterSnapshot? snapshot,
        out ChapterSnapshot? configuredSnapshot
    )
    {
        configuredSnapshot = null;
        if (snapshot is null || entries.Count == 0 || entries.Count > 2)
        {
            return false;
        }

        FoundChapter? originalChapter = null;
        FoundChapter? upscaledChapter = null;
        foreach (var (chapter, isFromUpscaledPath) in entries)
        {
            if (
                !string.Equals(chapter.RelativePath, canonicalPath, StringComparison.Ordinal)
                || !string.Equals(chapter.FileName, snapshot.FileName, StringComparison.Ordinal)
            )
            {
                return false;
            }

            if (isFromUpscaledPath)
            {
                if (upscaledChapter is not null)
                {
                    return false;
                }

                upscaledChapter = chapter;
            }
            else
            {
                if (originalChapter is not null)
                {
                    return false;
                }

                originalChapter = chapter;
            }
        }

        if (originalChapter is null && upscaledChapter is null)
        {
            return false;
        }

        if (upscaledChapter is null)
        {
            if (snapshot.IsUpscaled)
            {
                return false;
            }

            group.OriginalChapter = originalChapter;
            configuredSnapshot = snapshot;
            return true;
        }

        if (originalChapter is null)
        {
            // Upscaled-only is not a known healthy existing-chapter shape; fall back to old
            // detection/slow-path behavior.
            return false;
        }

        if (!snapshot.IsUpscaled)
        {
            return false;
        }

        group.OriginalChapter = originalChapter;
        group.UpscaledChapter = upscaledChapter;
        configuredSnapshot = snapshot;
        return true;
    }

    /// <summary>
    /// Gets the canonical path by removing _upscaled folder components.
    /// </summary>
    private static string GetCanonicalPath(string relativePath)
    {
        return ChapterProcessingService.GetCanonicalPath(relativePath);
    }

    /// <summary>
    /// Creates a chapter entity for an orphaned chapter group, handling both original and upscaled variants.
    /// Moves files to correct locations, fixes metadata, and handles duplicate detection.
    /// </summary>
    private async Task<OrphanChapterCreationOutcome> CreateChapterEntityForOrphanedChapterGroupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        Manga manga,
        LibraryScanCache? scanCache,
        OrphanScanSnapshot? snapshot,
        CancellationToken cancellationToken
    )
    {
        Chapter? addedChapter = null;
        try
        {
            if (group.OriginalChapter == null)
            {
                logger.LogWarning(
                    "Skipping upscaled-only orphan group '{CanonicalPath}': no original file to associate.",
                    group.CanonicalRelativePath
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            string notRoot = library.NotUpscaledLibraryPath;
            string? upscaledRoot = library.UpscaledLibraryPath;
            FoundChapter originalChapter = group.OriginalChapter;
            string canonicalRelative = ChapterArchivePath.Relative(
                manga.PrimaryTitle,
                originalChapter.FileName
            );
            string sourceOriginalPath = Path.Combine(notRoot, originalChapter.RelativePath);
            string targetOriginalPath = Path.Combine(notRoot, canonicalRelative);

            if (
                await IsExistingChapterOriginalPathAsync(
                    context,
                    library,
                    manga,
                    null,
                    sourceOriginalPath,
                    cancellationToken,
                    scanCache
                )
            )
            {
                logger.LogWarning(
                    "Orphaned original '{SourcePath}' is an existing chapter's original path. Leaving it untouched and skipping chapter creation.",
                    originalChapter.RelativePath
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            if (
                await IsExistingChapterOriginalPathAsync(
                    context,
                    library,
                    manga,
                    null,
                    targetOriginalPath,
                    cancellationToken,
                    scanCache
                )
            )
            {
                logger.LogWarning(
                    "Orphaned original canonical target '{TargetPath}' is an existing chapter's original path. Leaving it untouched and skipping chapter creation.",
                    canonicalRelative
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            async Task<bool> EnsureOriginalMetadataAsync(string archivePath)
            {
                MetadataEnsureResult result = await EnsureArchiveMetadataAsync(
                    archivePath,
                    manga.PrimaryTitle,
                    context,
                    library,
                    scanCache,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    cancellationToken
                );
                if (!result.IsSatisfied)
                {
                    logger.LogWarning(
                        "Could not ensure metadata for orphaned original '{TargetPath}' during chapter creation: {Reason}. Preserving the archive and its files and skipping chapter creation.",
                        archivePath,
                        result.Reason
                    );
                    return false;
                }

                return true;
            }

            async Task<bool> EnsureUpscaledMetadataAsync(string archivePath)
            {
                MetadataEnsureResult result = await EnsureArchiveMetadataAsync(
                    archivePath,
                    manga.PrimaryTitle,
                    context,
                    library,
                    scanCache,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    cancellationToken
                );
                if (!result.IsSatisfied)
                {
                    logger.LogWarning(
                        "Could not ensure metadata for orphaned upscaled archive '{TargetPath}' during chapter creation: {Reason}. Preserving the archive and its files and skipping chapter creation.",
                        archivePath,
                        result.Reason
                    );
                    return false;
                }

                return true;
            }

            if (!ArchiveFileSafety.MayReferToSamePath(sourceOriginalPath, targetOriginalPath))
            {
                if (File.Exists(targetOriginalPath))
                {
                    if (
                        File.Exists(sourceOriginalPath)
                        && !LibraryIntegrityFileOperations.FilesAreByteIdentical(
                            sourceOriginalPath,
                            targetOriginalPath
                        )
                    )
                    {
                        logger.LogWarning(
                            "Cannot create chapter entity for orphaned original '{SourcePath}': canonical path '{TargetPath}' already exists with different content. Preserving both files and skipping.",
                            originalChapter.RelativePath,
                            canonicalRelative
                        );
                        return OrphanChapterCreationOutcome.Refused;
                    }

                    if (File.Exists(sourceOriginalPath))
                    {
                        logger.LogInformation(
                            "Orphaned original '{SourcePath}' is byte-identical to existing canonical archive '{TargetPath}'. Creating chapter pointing at the canonical archive and leaving the source untouched.",
                            originalChapter.RelativePath,
                            canonicalRelative
                        );
                    }
                }
                else
                {
                    if (!File.Exists(sourceOriginalPath))
                    {
                        logger.LogWarning(
                            "Orphaned original file '{FileName}' at '{SourcePath}' does not exist. Skipping chapter creation.",
                            originalChapter.FileName,
                            sourceOriginalPath
                        );
                        return OrphanChapterCreationOutcome.Refused;
                    }

                    if (
                        !await TryMoveArchiveSameRootAsync(
                            sourceOriginalPath,
                            targetOriginalPath,
                            notRoot,
                            context,
                            library,
                            scanCache,
                            ownerChapterId: 0,
                            sourceTargetsOwnOriginal: false,
                            targetTargetsOwnOriginal: false,
                            sourceUsesOwnOrDistinctCandidateGuard: false,
                            "orphaned original chapter relocation",
                            cancellationToken
                        )
                    )
                    {
                        logger.LogWarning(
                            "Failed to move orphaned original '{SourcePath}' to canonical path '{TargetPath}'. Skipping chapter creation.",
                            originalChapter.RelativePath,
                            canonicalRelative
                        );
                        return OrphanChapterCreationOutcome.Refused;
                    }

                    logger.LogInformation(
                        "Moved orphaned original file '{FileName}' to correct location '{TargetPath}'.",
                        originalChapter.FileName,
                        canonicalRelative
                    );
                }
            }
            else if (!File.Exists(targetOriginalPath))
            {
                logger.LogWarning(
                    "Orphaned original file '{FileName}' at '{SourcePath}' does not exist. Skipping chapter creation.",
                    originalChapter.FileName,
                    targetOriginalPath
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            if (!await EnsureOriginalMetadataAsync(targetOriginalPath))
            {
                return OrphanChapterCreationOutcome.Refused;
            }

            bool hasUpscaled = false;
            string? finalUpscaledPath = null;
            if (group.UpscaledChapter != null)
            {
                if (string.IsNullOrEmpty(upscaledRoot))
                {
                    hasUpscaled = false;
                    logger.LogWarning(
                        "Skipping upscaled archive for orphaned chapter '{FileName}' during creation because the library has no upscaled library path configured.",
                        originalChapter.FileName
                    );
                }
                else
                {
                    string? sourceUpscaled = GetOrphanUpscaledSourcePath(library, group);
                    if (
                        sourceUpscaled != null
                        && (
                            ArchiveFileSafety.MayReferToSamePath(sourceUpscaled, targetOriginalPath)
                            || ArchiveFileSafety.MayReferToSamePath(
                                sourceUpscaled,
                                sourceOriginalPath
                            )
                            || await IsExistingChapterOriginalPathAsync(
                                context,
                                library,
                                manga,
                                null,
                                sourceUpscaled,
                                cancellationToken,
                                scanCache
                            )
                        )
                    )
                    {
                        logger.LogWarning(
                            "Archive '{SourcePath}' detected as upscaled for orphaned chapter '{FileName}' is an existing chapter original path; treating conservatively as the original and preserving it.",
                            sourceUpscaled,
                            originalChapter.FileName
                        );
                        sourceUpscaled = null;
                    }

                    string targetUpscaled = Path.Combine(upscaledRoot, canonicalRelative);
                    finalUpscaledPath = targetUpscaled;
                    bool targetExists = File.Exists(targetUpscaled);
                    bool sourceExists = sourceUpscaled != null && File.Exists(sourceUpscaled);

                    if (
                        sourceUpscaled != null
                        && ArchiveFileSafety.MayReferToSamePath(sourceUpscaled, targetUpscaled)
                    )
                    {
                        if (!targetExists)
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Expected upscaled archive '{TargetPath}' for orphaned chapter is missing.",
                                canonicalRelative
                            );
                        }
                        else
                        {
                            bool verified = await PagesEqualSafeAsync(
                                targetOriginalPath,
                                targetUpscaled
                            );
                            hasUpscaled = verified;
                            if (!verified)
                            {
                                logger.LogWarning(
                                    "Canonical upscaled archive '{TargetPath}' for orphaned chapter could not be verified against the original archive. Preserving it untouched and creating the chapter as not upscaled.",
                                    canonicalRelative
                                );
                            }
                        }
                    }
                    else if (targetExists)
                    {
                        bool sameContent =
                            sourceExists
                            && LibraryIntegrityFileOperations.FilesAreByteIdentical(
                                sourceUpscaled!,
                                targetUpscaled
                            );
                        bool targetValid = await PagesEqualSafeAsync(
                            targetOriginalPath,
                            targetUpscaled
                        );

                        if (targetValid)
                        {
                            hasUpscaled = true;
                            if (sourceExists)
                            {
                                logger.LogInformation(
                                    sameContent
                                        ? "Upscaled source '{SourcePath}' is byte-identical to existing canonical archive '{TargetPath}' and the target is verified. Leaving the source untouched."
                                        : "Upscaled source '{SourcePath}' is preserved while adopting verified canonical archive '{TargetPath}'.",
                                    sourceUpscaled,
                                    canonicalRelative
                                );
                            }
                        }
                        else
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Existing canonical upscaled archive '{TargetPath}' could not be verified against the original (source '{SourcePath}'). Preserving all files and creating the chapter as not upscaled.",
                                canonicalRelative,
                                sourceUpscaled
                            );
                        }
                    }
                    else if (sourceExists)
                    {
                        bool sourceVerified = await PagesEqualSafeAsync(
                            targetOriginalPath,
                            sourceUpscaled!
                        );
                        if (!sourceVerified)
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Orphaned upscaled file '{SourcePath}' for chapter '{FileName}' could not be verified against the original archive. Leaving it untouched at its current path and creating the chapter as not upscaled.",
                                sourceUpscaled,
                                originalChapter.FileName
                            );
                        }
                        else if (
                            await MoveUpscaledFileIntoLibraryAsync(
                                context,
                                library,
                                scanCache,
                                ownerChapterId: 0,
                                sourceUpscaled!,
                                canonicalRelative,
                                targetUpscaled,
                                cancellationToken
                            )
                        )
                        {
                            logger.LogInformation(
                                "Moved orphaned upscaled file '{FileName}' to canonical location '{TargetPath}'.",
                                group.UpscaledChapter.FileName,
                                canonicalRelative
                            );
                            hasUpscaled = true;
                        }
                        else
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Failed to move orphaned upscaled file '{SourcePath}' to canonical path '{TargetPath}'. Preserving the source untouched and creating the chapter as not upscaled.",
                                sourceUpscaled,
                                canonicalRelative
                            );
                        }
                    }
                    else
                    {
                        hasUpscaled = false;
                        logger.LogWarning(
                            "Both source upscaled archive '{SourcePath}' and canonical target '{TargetPath}' are missing for orphaned chapter '{FileName}'. Creating the chapter as not upscaled.",
                            sourceUpscaled,
                            canonicalRelative,
                            originalChapter.FileName
                        );
                    }
                }
            }

            if (
                hasUpscaled
                && finalUpscaledPath != null
                && !await EnsureUpscaledMetadataAsync(finalUpscaledPath)
            )
            {
                return OrphanChapterCreationOutcome.Refused;
            }

            var chapter = new Chapter
            {
                MangaId = manga.Id,
                Manga = manga,
                FileName = originalChapter.FileName,
                RelativePath = canonicalRelative,
                IsUpscaled = hasUpscaled,
            };

            await ApplyProfileFromDtoWithChapterServiceAsync(
                chapter,
                group.UpscalerProfileDto,
                cancellationToken
            );

            (
                OriginalArchiveIndex? createIndex,
                LibraryScanCache.LibraryMutationCommitEpoch? createEpoch
            ) = await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
            if (createIndex is null || createEpoch is null)
            {
                logger.LogWarning(
                    "Preserving orphaned chapter files '{FileName}' ({SeriesTitle}) without creating a chapter row because a fresh complete original archive index under the library mutation gate is unavailable.",
                    originalChapter.FileName,
                    manga.PrimaryTitle
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            ActivateMutationBatchContext(createEpoch);
            try
            {
                context.Chapters.Add(chapter);
                addedChapter = chapter;
                createEpoch.Batch.MarkMutationStarting();
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch
                {
                    InvalidateSharedOriginalIndex(library, scanCache);
                    createEpoch.Poison();
                    throw;
                }

                await PublishChapterOriginalIndexUpdateAsync(
                    context,
                    library,
                    scanCache,
                    chapter.Id,
                    chapter.MangaId != 0 ? chapter.MangaId : manga.Id,
                    chapter.RelativePath,
                    chapter.FileName,
                    cancellationToken
                );
                snapshot?.Upsert(ToChapterSnapshot(chapter));
            }
            finally
            {
                await DisposeTransientEpochAsync(createEpoch);
            }

            string variants =
                group.OriginalChapter != null && group.UpscaledChapter != null
                    ? "original and upscaled"
                : group.OriginalChapter != null ? "original only"
                : "upscaled only";

            logger.LogInformation(
                "Created chapter entity for orphaned files ({Variants}) '{FileName}' in series '{SeriesTitle}' (Library: '{LibraryName}')",
                variants,
                chapter.FileName,
                manga.PrimaryTitle,
                library.Name
            );

            return OrphanChapterCreationOutcome.Created;
        }
        catch (Exception ex)
        {
            if (addedChapter is not null)
            {
                try
                {
                    if (context.Entry(addedChapter).State != EntityState.Detached)
                    {
                        context.Entry(addedChapter).State = EntityState.Detached;
                    }
                }
                catch
                {
                    // Best effort; the caller also detaches uncertain tracked chapters and
                    // refreshes the snapshot keys from fresh database rows.
                }
            }

            logger.LogError(
                ex,
                "Failed to create chapter entity for orphaned chapter group with canonical path '{CanonicalPath}'",
                group.CanonicalRelativePath
            );
            return OrphanChapterCreationOutcome.DbMutationUncertain;
        }
    }

    private enum OrphanChapterCreationOutcome
    {
        Created,
        Refused,
        DbMutationUncertain,
    }

    private sealed class OrphanChapterLookup
    {
        public ChapterSnapshot? Snapshot { get; set; }
        public bool ExactPathMatch { get; set; }
        public Manga? Manga { get; set; }
        public bool Ambiguous { get; set; }
        public bool UniqueFileNameMatch { get; set; }
    }

    private sealed record SlowPathLookupCheck(bool StaleOrAmbiguous, bool UniqueFileNameMatch);

    /// <summary>
    /// Represents a group of chapter files (original and/or upscaled variants) that belong to the same logical chapter.
    /// </summary>
    private class ChapterGroup
    {
        public required string CanonicalRelativePath { get; set; }
        public FoundChapter? OriginalChapter { get; set; }
        public FoundChapter? UpscaledChapter { get; set; }
        public UpscalerProfileJsonDto? UpscalerProfileDto { get; set; }
        public bool DeferUpscalerProfileDetection { get; set; }
        public bool RequiresFileMovement { get; set; }
        public string? SourcePath { get; set; }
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
