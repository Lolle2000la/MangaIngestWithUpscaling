using System.Data;
using System.Linq.Expressions;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Services.MangaManagement;

[RegisterScoped]
public class MangaMerger(
    ApplicationDbContext dbContext,
    IMetadataHandlingService metadataHandling,
    IMangaMetadataChanger metadataChanger,
    ILogger<MangaMerger> logger,
    IFileSystem fileSystem,
    IChapterChangedNotifier chapterChangedNotifier,
    IDbContextFactory<ApplicationDbContext>? dbContextFactory = null,
    ITaskQueue? taskQueue = null,
    IDeletionMarkerQuery? deletionMarkers = null,
    UnifiedTaskScheduler? taskScheduler = null
) : IMangaMerger
{
    /// <summary>
    ///     Deterministic test seam invoked at the start of the committed-graph mapping so tests can
    ///     simulate a mapping failure after the merge transaction has committed.
    /// </summary>
    internal Action? BeforeMapCommittedMergeToCallerGraphForTests { get; set; }

    /// <summary>
    ///     Deterministic test seam invoked after planning succeeds and immediately before the
    ///     database mutation batch/transaction starts. Tests use it to simulate an external row
    ///     change between planning and the forced commit revalidation.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforeDatabaseMutationForTests { get; set; }

    /// <summary>
    ///     Deterministic test seam invoked after the merge transaction commits and after the
    ///     mutation version is published, but before the committed rows are read back. Tests use it
    ///     to simulate a post-commit failure or cancellation: when it throws, the post-commit
    ///     read-back is skipped and the planned commit values are mapped instead, exactly as a real
    ///     read-back failure would be.
    /// </summary>
    internal Func<CancellationToken, Task>? AfterDatabaseCommitForTests { get; set; }

    /// <summary>
    ///     Creates a fresh context for correctness-critical planning reads and the merge commit.
    ///     Returns null when neither a supplied factory nor the current context's options can create
    ///     one, so callers fail closed instead of silently using the shared circuit context.
    /// </summary>
    private ApplicationDbContext? TryCreateFreshContext()
    {
        if (dbContextFactory is not null)
        {
            try
            {
                return dbContextFactory.CreateDbContext();
            }
            catch
            {
                // Fall through to the options-based helper.
            }
        }

        return ChapterMergePendingRecovery.TryCreateFreshDbContext(dbContext);
    }

    private async Task<OriginalArchiveIndex> LoadFreshOriginalArchiveIndexAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext = TryCreateFreshContext();
        return freshContext is null
            ? await OriginalArchiveIndex.LoadForLibraryAsync(null!, library, cancellationToken)
            : await OriginalArchiveIndex.LoadForLibraryAsync(
                freshContext,
                library,
                cancellationToken
            );
    }

    private async Task TryEnqueueIntegrityRecoveryAsync(params Library?[] libraries)
    {
        try
        {
            await using ApplicationDbContext? recoveryContext = TryCreateFreshContext();
            if (recoveryContext is null)
            {
                logger.LogWarning(
                    "Cannot enqueue library integrity recovery after the merge: a fresh database context is unavailable."
                );
                return;
            }

            foreach (
                Library library in libraries
                    .OfType<Library>()
                    .GroupBy(library => library.Id)
                    .Select(group => group.First())
            )
            {
                await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                    recoveryContext,
                    taskQueue,
                    library,
                    logger,
                    CancellationToken.None
                );
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not enqueue library integrity recovery after the merge; the committed rows and file operations remain for the integrity checker."
            );
        }
    }

    private bool TryRemapMoveChaptersFromCommitted(
        MergeCommitData commit,
        Manga targetPrimaryPlan,
        IReadOnlyList<MergeOperation> mergeOperations
    )
    {
        var committedById = commit.Chapters.ToDictionary(chapter => chapter.Id);
        bool allMapped = true;
        foreach (MergeOperation operation in mergeOperations)
        {
            foreach (ChapterMoveOperation move in operation.ChapterMoves)
            {
                if (!committedById.TryGetValue(move.Chapter.Id, out Chapter? committed))
                {
                    allMapped = false;
                    continue;
                }

                move.Chapter = new Chapter
                {
                    Id = committed.Id,
                    Manga = targetPrimaryPlan,
                    MangaId = targetPrimaryPlan.Id,
                    FileName = committed.FileName,
                    RelativePath = committed.RelativePath,
                    IsUpscaled = committed.IsUpscaled,
                    UpscalerProfileId = committed.UpscalerProfileId,
                    CreatedAt = committed.CreatedAt,
                    ModifiedAt = committed.ModifiedAt,
                };
            }
        }

        return allMapped;
    }

    /// <inheritdoc/>
    public async Task MergeAsync(
        Manga primary,
        IEnumerable<Manga> mergedInto,
        CancellationToken cancellationToken = default
    )
    {
        if (!dbContext.Entry(primary).Reference(m => m.Library).IsLoaded)
            await dbContext.Entry(primary).Reference(m => m.Library).LoadAsync(cancellationToken);
        if (!dbContext.Entry(primary).Collection(m => m.OtherTitles).IsLoaded)
        {
            await dbContext
                .Entry(primary)
                .Collection(m => m.OtherTitles)
                .LoadAsync(cancellationToken);
        }

        if (primary.Library == null)
        {
            logger.LogError(
                "Primary manga {MangaId} (Title: {PrimaryTitle}) must have an associated library to be a merge target. Aborting merge.",
                primary.Id,
                primary.PrimaryTitle
            );
            return;
        }

        List<Manga> sourceCandidates = mergedInto.ToList();

        // Preempt cancellable tasks overlapping the primary or source mangas when the unified
        // scheduler is available. Existing DB/filesystem gates remain the authoritative barrier.
        using IDisposable? schedulerLease = taskScheduler is not null
            ? await taskScheduler.AcquireExclusiveOrPreemptAsync(
                sourceCandidates
                    .Select(m => m.Id)
                    .Append(primary.Id)
                    .Distinct()
                    .Select(id => TaskLockRequest.Manga(id, TaskLockMode.Exclusive))
                    .ToArray(),
                $"Merging {sourceCandidates.Count} manga(s) into {primary.Id}",
                cancellationToken: cancellationToken
            )
            : null;

        List<Manga> activeSourceMangas = [];
        List<int> missingSourceMangas = [];
        Manga? plannedPrimary = null;
        MergePreflightPlan? mergePlan = null;
        OriginalArchivePreflightEvaluation<MergePreflightPlan> evaluation;

        // The merge preflight loads every involved library's original archive index optimistically
        // outside any library gate, reading fresh detached manga/library/chapter rows through a
        // fresh context on every bounded retry attempt and re-running root validation, path
        // resolution, existence probes and protection evaluations on them. The caller-owned graph
        // is never mutated by planning, so a refusal leaves it clean/Unchanged. Planning releases
        // nothing it never acquired; writers serialize only against the brief post-validation and
        // the later merge commit batch.
        while (true)
        {
            await using ApplicationDbContext? preflightContext = TryCreateFreshContext();
            evaluation = preflightContext is null
                ? OriginalArchivePreflightEvaluation<MergePreflightPlan>.Failure(
                    OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason
                )
                : await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                    preflightContext,
                    async token =>
                    {
                        var libraries = new List<Library>();
                        var seenLibraryIds = new HashSet<int>();
                        var resolvedSources = new List<Manga>();
                        var resolvedMissingSources = new List<int>();
                        plannedPrimary = null;

                        ApplicationDbContext? planningContext = TryCreateFreshContext();
                        if (planningContext is null)
                        {
                            logger.LogError(
                                "Refusing to merge into manga {MangaId} ({PrimaryTitle}): a fresh database context is unavailable for planning validation. No files or database rows were changed.",
                                primary.Id,
                                primary.PrimaryTitle
                            );
                            activeSourceMangas = resolvedSources;
                            missingSourceMangas = resolvedMissingSources;
                            return Array.Empty<Library>();
                        }

                        await using (planningContext)
                        {
                            Manga? freshPrimary = await LoadFreshMangaForPlanningAsync(
                                planningContext,
                                primary.Id,
                                token
                            );
                            if (freshPrimary is null || freshPrimary.Library is null)
                            {
                                activeSourceMangas = resolvedSources;
                                missingSourceMangas = resolvedMissingSources;
                                return Array.Empty<Library>();
                            }

                            plannedPrimary = freshPrimary;
                            libraries.Add(freshPrimary.Library);
                            seenLibraryIds.Add(freshPrimary.Library.Id);

                            foreach (Manga source in sourceCandidates)
                            {
                                Manga? freshSource = await LoadFreshMangaForPlanningAsync(
                                    planningContext,
                                    source.Id,
                                    token
                                );
                                if (freshSource is null)
                                {
                                    resolvedMissingSources.Add(source.Id);
                                    continue;
                                }

                                resolvedSources.Add(freshSource);
                                if (
                                    freshSource.Library is not null
                                    && seenLibraryIds.Add(freshSource.Library.Id)
                                )
                                {
                                    libraries.Add(freshSource.Library);
                                }
                            }
                        }

                        activeSourceMangas = resolvedSources;
                        missingSourceMangas = resolvedMissingSources;
                        return libraries;
                    },
                    logger,
                    (indexes, token) =>
                        EvaluateMergePreflightAsync(
                            plannedPrimary ?? primary,
                            activeSourceMangas,
                            indexes,
                            token
                        ),
                    cancellationToken
                );

            if (evaluation.Succeeded && evaluation.Value is not null)
            {
                mergePlan = evaluation.Value;
                break;
            }

            // A failed primary (or unattributable) index refuses the whole merge; a failure limited
            // to a source library skips only the sources in that library and retries for the rest.
            int? primaryLibraryId = primary.Library?.Id;
            bool primaryFailed =
                primaryLibraryId is int failedPrimaryId
                && evaluation.FailedLibraries.ContainsKey(failedPrimaryId);
            HashSet<int> failedSourceLibraryIds = evaluation
                .FailedLibraries.Keys.Where(id => id != primaryLibraryId)
                .ToHashSet();
            List<Manga> filteredCandidateSources = sourceCandidates
                .Where(source =>
                    source.Library is null || !failedSourceLibraryIds.Contains(source.Library.Id)
                )
                .ToList();
            bool skippedAnySource = filteredCandidateSources.Count < sourceCandidates.Count;
            if (!primaryFailed && skippedAnySource && evaluation.FailedLibraries.Count > 0)
            {
                foreach (
                    Manga skipped in sourceCandidates.Where(source =>
                        source.Library is not null
                        && evaluation.FailedLibraries.ContainsKey(source.Library.Id)
                    )
                )
                {
                    string sourceReason = evaluation.FailedLibraries[skipped.Library!.Id];
                    logger.LogError(
                        "Refusing to merge source manga {MangaId} ({PrimaryTitle}): the source library original archive index is incomplete ({Reason}). Skipping this source and leaving its files untouched.",
                        skipped.Id,
                        skipped.PrimaryTitle,
                        sourceReason
                    );
                }

                sourceCandidates = filteredCandidateSources;
                continue;
            }

            string refusalReason = evaluation.RefusalReason
                ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
            logger.LogError(
                "Refusing to merge into manga {MangaId} ({PrimaryTitle}): the target library original archive index is incomplete ({Reason}). No files or database rows were changed.",
                primary.Id,
                primary.PrimaryTitle,
                refusalReason
            );
            return;
        }

        foreach (int missingMangaId in missingSourceMangas)
        {
            logger.LogError(
                "Refusing to merge source manga {MangaId}: the manga row no longer exists. Skipping this source and leaving its files untouched.",
                missingMangaId
            );
        }

        if (mergePlan.PrimaryRootFailure is not null)
        {
            LogMergePlanningRefusal(mergePlan.PrimaryRootFailure);
            return;
        }

        Library primaryLibrary = mergePlan.PrimaryLibrary!;
        Manga primaryPlan = mergePlan.Primary!;
        if (
            !evaluation.Indexes.TryGetValue(
                primaryLibrary.Id,
                out OriginalArchiveIndex? resolvedPrimaryOriginals
            )
        )
        {
            string refusalReason = evaluation.RefusalReason
                ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
            logger.LogError(
                "Refusing to merge into manga {MangaId} ({PrimaryTitle}): the target library original archive index is incomplete ({Reason}). No files or database rows were changed.",
                primary.Id,
                primary.PrimaryTitle,
                refusalReason
            );
            return;
        }

        OriginalArchiveIndex primaryOriginals = resolvedPrimaryOriginals!;
        List<SourceMergePlan> sourcePlans = mergePlan.SourcePlans;
        // Snapshot the pre-transaction entries for protection checks after the rows move. The
        // transaction commits the chapters' new primary-library relative paths before files move,
        // so reloading rows then would neither prove old source paths nor allow canonical targets;
        // each successfully moved target is appended so later moves never overwrite it.
        var primaryEntrySnapshot = primaryOriginals.Entries.ToList();

        // Step 1 continued: process refusals/skips and read metadata for approved chapter moves
        // from the optimistic preflight plan, then collect the merge operations.
        var mergeOperations = new List<MergeOperation>();
        var mangasToRemove = new List<Manga>();
        foreach (var sourcePlan in sourcePlans)
        {
            if (sourcePlan.SkipManga)
            {
                if (sourcePlan.Failure is not null)
                {
                    LogMergePlanningRefusal(sourcePlan.Failure);
                }

                continue;
            }

            Manga manga = sourcePlan.Manga;

            if (sourcePlan.NoLibrary)
            {
                foreach (var chapter in manga.Chapters)
                {
                    logger.LogWarning(
                        "Manga {MangaId} does not have a library associated. Skipping chapter {ChapterFileName}.",
                        manga.Id,
                        chapter.FileName
                    );
                }

                if (manga.Chapters.Count == 0)
                {
                    mangasToRemove.Add(manga);
                    mergeOperations.Add(
                        new MergeOperation
                        {
                            SourceManga = manga,
                            ChapterMoves = [],
                            TitlesToTransfer = GetTitlesToTransfer(manga, primaryPlan),
                            SourceOriginals = primaryOriginals.Clone(),
                            TargetOriginals = primaryOriginals.Clone(),
                            SourceEntries = primaryOriginals.Entries.ToList(),
                            TargetEntries = primaryEntrySnapshot,
                            SourceNotUpscaledRoot = null,
                        }
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Cannot move all chapters for manga {MangaId} ({PrimaryTitle}). Manga will not be merged.",
                        manga.Id,
                        manga.PrimaryTitle
                    );
                }

                continue;
            }

            OriginalArchiveIndex sourceOriginals = sourcePlan.SourceOriginals!;
            var chaptersToMove = new List<ChapterMoveOperation>();
            var canMoveAllChapters = true;

            foreach (var chapterPlan in sourcePlan.Chapters)
            {
                Chapter chapter = chapterPlan.Chapter;
                if (chapterPlan.PreSkip == ChapterPreSkipKind.SourcePathUnresolved)
                {
                    logger.LogError(
                        "Refusing to move chapter {fileName} from {MangaId}: {Error}. Skipping this source and leaving its files untouched.",
                        chapter.FileName,
                        manga.Id,
                        chapterPlan.SourcePathError
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                if (chapterPlan.PreSkip == ChapterPreSkipKind.SourceMissing)
                {
                    logger.LogWarning(
                        "Chapter {fileName} does not exist in {LibraryId} for {MangaId}. Therefore skipping.",
                        chapter.FileName,
                        manga.LibraryId,
                        manga.Id
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                string chapterPath = chapterPlan.SourcePath!;
                ArchiveDecision sourceDecision = chapterPlan.SourceDecision!.Value;
                if (sourceDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    logger.LogWarning(
                        "Cannot move chapter {fileName} from {sourcePath}: {Reason}. Skipping this source and preserving all files and database rows.",
                        chapter.FileName,
                        chapterPath,
                        sourceDecision.Reason
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                if (chapterPlan.TargetPath is not string targetPath)
                {
                    logger.LogError(
                        "Refusing to move chapter {fileName} into the target library: {Error}. Skipping this source and leaving its files untouched.",
                        chapter.FileName,
                        chapterPlan.TargetPathError
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                ArchiveDecision targetPrimaryDecision = chapterPlan.TargetPrimaryDecision!.Value;
                ArchiveDecision targetSourceDecision = chapterPlan.TargetSourceDecision!.Value;
                if (
                    targetPrimaryDecision.Action != ArchiveMutationDecision.Proceed
                    || targetSourceDecision.Action != ArchiveMutationDecision.Proceed
                )
                {
                    string targetReason =
                        targetPrimaryDecision.Action != ArchiveMutationDecision.Proceed
                            ? targetPrimaryDecision.Reason
                            : targetSourceDecision.Reason;
                    logger.LogWarning(
                        "Cannot move chapter {fileName} to {targetPath}: the target aliases a protected original archive ({Reason}). Skipping this source and preserving all files and database rows.",
                        chapter.FileName,
                        targetPath,
                        targetReason
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                if (chapterPlan.TargetExists)
                {
                    logger.LogWarning(
                        "Chapter {fileName} already exists in the target path {targetPath}. Skipping.",
                        chapter.FileName,
                        targetPath
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                // Check if we can read existing metadata
                ExtractedMetadata? existingMetadata = null;
                try
                {
                    existingMetadata = await metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
                        chapterPath
                    );
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to read metadata from {chapterPath}. Skipping.",
                        chapterPath
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                string? upscaledSourcePath = null;
                if (
                    chapter.IsUpscaled
                    && manga.Library?.UpscaledLibraryPath != null
                    && !string.IsNullOrEmpty(manga.Library.UpscaledLibraryPath)
                )
                {
                    upscaledSourcePath = Path.Combine(
                        manga.Library.UpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    if (!File.Exists(upscaledSourcePath))
                    {
                        upscaledSourcePath = null; // File doesn't exist, skip upscaled move
                    }
                }

                chaptersToMove.Add(
                    new ChapterMoveOperation
                    {
                        Chapter = chapter,
                        SourcePath = chapterPath,
                        TargetPath = targetPath,
                        UpscaledSourcePath = upscaledSourcePath,
                        ExistingMetadata = existingMetadata,
                        NewRelativePath = Path.GetRelativePath(
                            primaryLibrary.NotUpscaledLibraryPath,
                            targetPath
                        ),
                    }
                );
            }

            if (canMoveAllChapters && chaptersToMove.Count > 0)
            {
                mergeOperations.Add(
                    new MergeOperation
                    {
                        SourceManga = manga,
                        ChapterMoves = chaptersToMove,
                        TitlesToTransfer = GetTitlesToTransfer(manga, primaryPlan),
                        SourceOriginals = sourceOriginals.Clone(),
                        TargetOriginals = primaryOriginals.Clone(),
                        SourceEntries = sourceOriginals.Entries.ToList(),
                        TargetEntries = primaryEntrySnapshot,
                        SourceNotUpscaledRoot = manga.Library?.NotUpscaledLibraryPath,
                    }
                );

                if (chaptersToMove.Count == manga.Chapters.Count)
                {
                    mangasToRemove.Add(manga);
                }
            }
            else if (chaptersToMove.Count == 0 && manga.Chapters.Count == 0)
            {
                // The merged manga has no chapters at all; titles can still be transferred.
                mangasToRemove.Add(manga);
                mergeOperations.Add(
                    new MergeOperation
                    {
                        SourceManga = manga,
                        ChapterMoves = [],
                        TitlesToTransfer = GetTitlesToTransfer(manga, primaryPlan),
                        SourceOriginals = sourceOriginals.Clone(),
                        TargetOriginals = primaryOriginals.Clone(),
                        SourceEntries = sourceOriginals.Entries.ToList(),
                        TargetEntries = primaryEntrySnapshot,
                        SourceNotUpscaledRoot = manga.Library?.NotUpscaledLibraryPath,
                    }
                );
            }
            else
            {
                logger.LogWarning(
                    "Cannot move all chapters for manga {MangaId} ({PrimaryTitle}). Manga will not be merged.",
                    manga.Id,
                    manga.PrimaryTitle
                );
            }
        }

        if (mergeOperations.Count == 0)
        {
            logger.LogWarning("No merge operations can be performed. Aborting merge.");
            return;
        }

        if (BeforeDatabaseMutationForTests is not null)
        {
            await BeforeDatabaseMutationForTests(cancellationToken);
        }

        // Step 2: Perform database operations in a transaction under a dedicated fresh write
        // context. The library mutation gate for every affected library is held across the forced
        // row revalidation, the guarded updates, the commit and the version publication, so a
        // snapshot cannot capture the committed rows with the pre-commit version, an external
        // row change after planning fails closed with no database mutation, and a failed or
        // rolled-back transaction publishes nothing. The caller-owned context is never written,
        // so unrelated pending tracked changes are never flushed by the merge.
        string?[] graphRoots = LibraryGraphMutationVersioning.ConfiguredRoots(
            new[] { primaryLibrary }
                .Concat(mergeOperations.Select(operation => operation.SourceManga.Library))
                .ToArray()
        );
        LibraryMutationBatch? mergeBatch = null;
        bool canApplyUpscaledFromCommittedContext = true;
        try
        {
            mergeBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                graphRoots,
                cancellationToken
            );
            MergeCommitData? commit = await CommitMergeToFreshContextAsync(
                primaryPlan,
                mergeOperations,
                mangasToRemove,
                mergeBatch,
                cancellationToken
            );
            if (commit is null)
            {
                return;
            }

            // The single mutation version was already published inside the commit while the batch
            // still held every affected library gate (immediately after the commit and before the
            // post-commit read-back), so a read-back failure cannot leave the committed
            // transaction unpublished. Do not publish a second time here.

            // Map the committed rows onto the caller's tracked graph so callers and the UI see
            // the merge result, the source mangas are gone and every affected entry is left
            // Unchanged (no dirty state from this merge). A mapping failure has already left the
            // database committed, so do not continue with the stale detached planning chapters:
            // rebase every chapter move on the committed rows/primary library, and schedule
            // integrity recovery because the caller graph could not be reconciled.
            try
            {
                MapCommittedMergeToCallerGraph(commit, primary, sourceCandidates, mergeOperations);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to map the committed merge onto the caller's tracked graph for manga {MangaId} ({PrimaryTitle}). The merge is committed; rebasing the remaining file operations on the committed target rows and scheduling integrity recovery.",
                    primary.Id,
                    primary.PrimaryTitle
                );
                canApplyUpscaledFromCommittedContext = TryRemapMoveChaptersFromCommitted(
                    commit,
                    primaryPlan,
                    mergeOperations
                );
                await TryEnqueueIntegrityRecoveryAsync(
                    new[] { (Library?)primaryLibrary }
                        .Concat(mergeOperations.Select(operation => operation.SourceManga.Library))
                        .ToArray()
                );
            }
        }
        finally
        {
            try
            {
                mergeBatch?.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to dispose the library mutation batch after the merge into manga {MangaId} ({PrimaryTitle}). The committed merge is kept and the file operations continue.",
                    primary.Id,
                    primary.PrimaryTitle
                );
            }
        }

        // Step 3: If database transaction succeeded, perform file operations and metadata updates.
        //
        // The operation-scoped workspace holds one validated, version-current snapshot per library
        // side so every chapter boundary reuses an O(1) clone instead of rebuilding the full index
        // per chapter. Both slots are seeded from the validated preflight snapshots — whose entries
        // are exactly the pre-transaction filesystem-truth entries the boundaries need — and
        // settled once against the merge commit's own single publication over every affected
        // library's roots, so the first chapter already starts from current baselines. Any later
        // unexpected version change fails a settlement closed: the slot drops and the next
        // acquisition reloads a fresh index through the raw loader.
        var indexWorkspace = new LibraryIndexWorkspace();
        const string sourceOriginalsSlot = "merger-source-originals";
        const string targetOriginalsSlot = "merger-target-originals";
        Library seedTargetLibrary = primaryLibrary;
        LibraryRootSet seedTargetRoots = LibraryRootSet.Create(
            LibraryMutationValidation.ConfiguredRoots(seedTargetLibrary)
        );
        indexWorkspace.Seed(targetOriginalsSlot, seedTargetRoots, primaryOriginals.Clone());
        if (
            !await indexWorkspace.SettleAsync(
                targetOriginalsSlot,
                seedTargetRoots,
                null,
                null,
                cancellationToken
            )
        )
        {
            logger.LogWarning(
                "Could not settle the merge workspace target snapshot after the database commit: the library mutation versions changed in an unexpected way; chapter boundaries will reload a fresh index instead."
            );
        }

        foreach (var operation in mergeOperations)
        {
            OnOperationStarting?.Invoke(
                operation.SourceManga.Id,
                operation.SourceOriginals,
                operation.TargetOriginals
            );
            Library? sourceLibrary = operation.SourceManga.Library;
            Library targetLibrary = primaryLibrary;
            string sourceRoot = operation.SourceNotUpscaledRoot ?? string.Empty;
            string targetRoot = targetLibrary.NotUpscaledLibraryPath;
            bool sameLibrary = AreSameLibrary(sourceLibrary, targetLibrary);

            // Seed this operation's source slot. Cross-library it keeps the preflight source
            // entries verbatim; same-library both sides protect the union of the source's
            // pre-transaction entries and the shared, growing target entries, so the source side
            // is rebuilt from the current lists once per operation. The settlement verifies the
            // merge commit's single publication is still the only version change (true for the
            // first operation; a later operation's settlement fails closed and its first chapter
            // acquisition simply reloads).
            //
            // This WithEntries is an intentional structural whole-set SEED, not a migratable
            // delta fallback: a same-library merge must protect the UNION of two independently
            // growing entry lists (source + shared target), which no per-chapter delta can
            // express because neither list is a bounded chapter delta of the other. It runs once
            // per operation (not per chapter) and is enumerated in the WithEntries architecture
            // guard's allowed call sites.
            if (
                operation.ChapterMoves.Count > 0
                && sourceLibrary is not null
                && !string.IsNullOrWhiteSpace(sourceRoot)
                && !string.IsNullOrWhiteSpace(targetRoot)
            )
            {
                LibraryRootSet sourceSeedRoots = LibraryRootSet.Create(
                    LibraryMutationValidation.ConfiguredRoots(sourceLibrary)
                );
                OriginalArchiveIndex sourceSeed = sameLibrary
                    ? operation.SourceOriginals.WithEntries(
                        CombineEntries(operation.SourceEntries, operation.TargetEntries)
                    )
                    : operation.SourceOriginals.Clone();
                indexWorkspace.Seed(sourceOriginalsSlot, sourceSeedRoots, sourceSeed);
                if (
                    !await indexWorkspace.SettleAsync(
                        sourceOriginalsSlot,
                        sourceSeedRoots,
                        null,
                        null,
                        cancellationToken
                    )
                )
                {
                    logger.LogWarning(
                        "Could not settle the merge workspace source snapshot for manga {MangaId}: the library mutation versions changed in an unexpected way; its chapter boundaries will reload a fresh index instead.",
                        operation.SourceManga.Id
                    );
                }
            }

            foreach (var chapterMove in operation.ChapterMoves)
            {
                try
                {
                    var targetDir = Path.GetDirectoryName(chapterMove.TargetPath);
                    if (targetDir != null)
                    {
                        MergeTargetDirectoryOutcome dirOutcome =
                            await EnsureMergeTargetDirectoryUnderGateAsync(
                                targetLibrary,
                                targetDir,
                                () =>
                                    sameLibrary
                                        ? CombineEntries(
                                            operation.TargetEntries,
                                            operation.SourceEntries
                                        )
                                        : CombineEntries(operation.TargetEntries),
                                indexWorkspace,
                                targetOriginalsSlot,
                                cancellationToken
                            );
                        if (dirOutcome == MergeTargetDirectoryOutcome.Refused)
                        {
                            throw new InvalidOperationException(
                                $"Could not create or validate the target directory '{targetDir}' under the library mutation gate."
                            );
                        }

                        if (dirOutcome == MergeTargetDirectoryOutcome.Created)
                        {
                            await SettleAfterTargetDirectoryCreationAsync(
                                indexWorkspace,
                                sourceOriginalsSlot,
                                targetOriginalsSlot,
                                sourceLibrary,
                                targetLibrary,
                                sameLibrary,
                                cancellationToken
                            );
                        }
                    }

                    if (
                        string.IsNullOrWhiteSpace(sourceRoot)
                        || sourceLibrary is null
                        || string.IsNullOrWhiteSpace(targetRoot)
                    )
                    {
                        throw new InvalidOperationException(
                            "Cannot resolve the source or target library root for the chapter file operation."
                        );
                    }

                    // The workspace adapters below supply the authoritative under-gate snapshots
                    // and replace these passed protected instances for every evaluation: with a
                    // loader supplied, the boundary only null-checks the protected indexes
                    // (cross-root shape validation), skips the pre-gate evaluation and snapshot
                    // validation, and invalidates them after the move (idempotent across
                    // iterations). The raw loaders behind the adapters rebuild a snapshot only
                    // when a slot was dropped, folding in the current filesystem-truth entries
                    // (the committed rows already point at the post-move paths) with the loaded
                    // library's current gate versions and metadata.
                    FreshOriginalArchiveIndexLoader rawSourceLoader = CreateFreshSnapshotLoader(
                        sourceLibrary,
                        () =>
                            sameLibrary
                                ? CombineEntries(operation.SourceEntries, operation.TargetEntries)
                                : CombineEntries(operation.SourceEntries)
                    );
                    FreshOriginalArchiveIndexLoader rawTargetLoader = CreateFreshSnapshotLoader(
                        targetLibrary,
                        () =>
                            sameLibrary
                                ? CombineEntries(operation.TargetEntries, operation.SourceEntries)
                                : CombineEntries(operation.TargetEntries)
                    );
                    LibraryRootSet sourceBoundaryRoots = LibraryRootSet.Create([sourceRoot]);
                    LibraryRootSet targetBoundaryRoots = LibraryRootSet.Create([targetRoot]);

                    // Update metadata in the source file before moving. This rewrites the chapter's
                    // own original, so the boundary proves the source path matches that chapter's
                    // recorded original and is distinct from every other chapter's original; a
                    // failed metadata update is never treated as success and the file is not moved.
                    MetadataEnsureResult metadataResult =
                        await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                            metadataHandling,
                            logger,
                            chapterMove.SourcePath,
                            primaryPlan.PrimaryTitle!,
                            cancellationToken,
                            protectedOriginals: operation.SourceOriginals,
                            ownerChapterId: chapterMove.Chapter.Id,
                            operationTargetsOwnOriginal: true,
                            freshOriginalsLoader: indexWorkspace.CreateFreshLoaderAdapter(
                                sourceOriginalsSlot,
                                sourceBoundaryRoots,
                                rawSourceLoader
                            ),
                            libraryRoots: [sourceRoot]
                        );
                    if (metadataResult.Status == MetadataEnsureStatus.Updated)
                    {
                        // The metadata rewrite published exactly one mutation over the source
                        // root: settle the source slot against it so the next chapter reuses the
                        // refreshed baseline. A same-library merge publishes over the shared root,
                        // so the target slot's captured generation for it is stale too: settle
                        // both slots against the same publication under one validation batch.
                        await SettleWorkspaceAfterMetadataEnsureAsync(
                            indexWorkspace,
                            sourceOriginalsSlot,
                            targetOriginalsSlot,
                            sourceLibrary,
                            targetLibrary,
                            sameLibrary,
                            LibraryRootSet.Create([sourceRoot]),
                            sameLibrary ? LibraryRootSet.Create([targetRoot]) : null,
                            cancellationToken
                        );
                    }
                    else if (metadataResult.Status == MetadataEnsureStatus.Failed)
                    {
                        // A failed ensure may still have published (the batch is marked before the
                        // write): settle with no expected publication so an actual publication
                        // drops the affected slots fail-closed while an unchanged baseline keeps
                        // them.
                        await SettleWorkspaceAfterMetadataEnsureAsync(
                            indexWorkspace,
                            sourceOriginalsSlot,
                            targetOriginalsSlot,
                            sourceLibrary,
                            targetLibrary,
                            sameLibrary,
                            null,
                            null,
                            cancellationToken
                        );
                    }

                    if (!metadataResult.IsSatisfied)
                    {
                        throw new InvalidOperationException(
                            $"Metadata update failed for chapter file '{chapterMove.SourcePath}': {metadataResult.Reason}"
                        );
                    }

                    // Move the main chapter file through the guarded cross-root boundary: it
                    // re-validates the source as this chapter's own original and the target as
                    // distinct from every original of both libraries inside the alias-aware gate,
                    // never overwrites an existing target and verifies the resulting state. Both
                    // workspace loaders run under the boundary's library gate and replace the
                    // pre-transaction snapshots, failing closed if stale/incomplete/unversioned.
                    ArchiveDecision moveDecision =
                        await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
                            fileSystem,
                            chapterMove.SourcePath,
                            chapterMove.TargetPath,
                            sourceRoot,
                            targetRoot,
                            logger,
                            operation.SourceOriginals,
                            operation.TargetOriginals,
                            chapterMove.Chapter.Id,
                            cancellationToken,
                            freshSourceOriginalsLoader: indexWorkspace.CreateFreshLoaderAdapter(
                                sourceOriginalsSlot,
                                sourceBoundaryRoots,
                                rawSourceLoader
                            ),
                            freshTargetOriginalsLoader: indexWorkspace.CreateFreshLoaderAdapter(
                                targetOriginalsSlot,
                                targetBoundaryRoots,
                                rawTargetLoader
                            )
                        );
                    if (moveDecision.Action == ArchiveMutationDecision.Preserve)
                    {
                        // The move published over both roots but the resulting file state is
                        // ambiguous: drop both slots so the next chapter reloads fresh from the
                        // database instead of settling deltas against an unknown filesystem.
                        indexWorkspace.Drop(sourceOriginalsSlot);
                        indexWorkspace.Drop(targetOriginalsSlot);
                    }

                    if (moveDecision.Action != ArchiveMutationDecision.Proceed)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to move chapter file '{chapterMove.SourcePath}' to '{chapterMove.TargetPath}': {moveDecision.Reason}"
                        );
                    }

                    operation.TargetEntries.Add(
                        new OriginalArchiveEntry(chapterMove.Chapter.Id, chapterMove.TargetPath)
                    );

                    // The committed move published exactly one mutation over the source and target
                    // roots: settle both slots under one validation batch over their union of
                    // captured roots, folding the moved target into the protected entry sets (the
                    // source side only for a same-library merge, mirroring its union snapshot).
                    await SettleAfterChapterMoveAsync(
                        indexWorkspace,
                        sourceOriginalsSlot,
                        targetOriginalsSlot,
                        sourceLibrary,
                        targetLibrary,
                        sameLibrary,
                        sourceRoot,
                        targetRoot,
                        chapterMove,
                        cancellationToken
                    );

                    _ = chapterChangedNotifier.Notify(chapterMove.Chapter, false);

                    // Handle upscaled file if it exists
                    if (
                        chapterMove.UpscaledSourcePath != null
                        && primaryLibrary.UpscaledLibraryPath != null
                    )
                    {
                        if (!canApplyUpscaledFromCommittedContext)
                        {
                            logger.LogError(
                                "Skipping upscaled title application for chapter {fileName} in manga {MangaId} because the committed chapter mapping did not resolve a safe target context; scheduling integrity recovery.",
                                chapterMove.Chapter.FileName,
                                operation.SourceManga.Id
                            );
                            await TryEnqueueIntegrityRecoveryAsync(primaryLibrary, sourceLibrary);
                            continue;
                        }

                        try
                        {
                            await ApplyUpscaledTitleInWorkspaceAsync(
                                metadataChanger,
                                indexWorkspace,
                                targetOriginalsSlot,
                                sourceOriginalsSlot,
                                targetLibrary,
                                sourceLibrary,
                                sameLibrary,
                                chapterMove.Chapter,
                                primaryPlan.PrimaryTitle!,
                                chapterMove.UpscaledSourcePath,
                                rawTargetLoader,
                                rawSourceLoader,
                                seedTargetRoots,
                                cancellationToken
                            );
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(
                                ex,
                                "Failed to update metadata of upscaled chapter {fileName} in {MangaId}; scheduling integrity recovery.",
                                chapterMove.Chapter.FileName,
                                operation.SourceManga.Id
                            );
                            await TryEnqueueIntegrityRecoveryAsync(primaryLibrary, sourceLibrary);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to move chapter {fileName} from {sourcePath} to {targetPath}. Database changes have been committed.",
                        chapterMove.Chapter.FileName,
                        chapterMove.SourcePath,
                        chapterMove.TargetPath
                    );
                }
            }

            // Clean up empty source directories
            if (operation.SourceManga.Library != null)
            {
                string notUpscaledMangaDir = Path.Combine(
                    operation.SourceManga.Library.NotUpscaledLibraryPath,
                    operation.SourceManga.PrimaryTitle
                );
                bool notUpscaledDeleted = await DeleteEmptyDirectoryUnderGateAsync(
                    indexWorkspace,
                    sourceOriginalsSlot,
                    operation.SourceManga.Library,
                    notUpscaledMangaDir,
                    cancellationToken
                );
                if (!notUpscaledDeleted)
                {
                    logger.LogWarning(
                        "Manga {MangaId} was removed but the folder {notUpscaledMangaDir} was not empty.",
                        operation.SourceManga.Id,
                        notUpscaledMangaDir
                    );
                }

                if (operation.SourceManga.Library.UpscaledLibraryPath != null)
                {
                    string upscaledMangaDir = Path.Combine(
                        operation.SourceManga.Library.UpscaledLibraryPath,
                        operation.SourceManga.PrimaryTitle
                    );
                    await DeleteEmptyDirectoryUnderGateAsync(
                        indexWorkspace,
                        sourceOriginalsSlot,
                        operation.SourceManga.Library,
                        upscaledMangaDir,
                        cancellationToken
                    );
                }
            }
        }

        // Clean up empty subdirectories in all affected library paths, each under its library's
        // mutation session with a fresh versioned index.
        foreach (
            Library uniqueLibrary in mergeOperations
                .Select(operation => operation.SourceManga.Library)
                .Where(library => library is not null)
                .Distinct()
        )
        {
            string cleanupSlot = AreSameLibrary(uniqueLibrary, primaryLibrary)
                ? targetOriginalsSlot
                : sourceOriginalsSlot;
            await DeleteEmptySubfoldersUnderGateAsync(
                indexWorkspace,
                cleanupSlot,
                uniqueLibrary!,
                cancellationToken
            );
        }
    }

    /// <summary>Test seam invoked once per planned merge operation before its file work starts.</summary>
    internal Action<
        int,
        OriginalArchiveIndex,
        OriginalArchiveIndex
    >? OnOperationStarting { get; set; }

    private static bool SameLibraryIdentity(Library first, Library second) =>
        ReferenceEquals(first, second) || (first.Id != 0 && first.Id == second.Id);

    private static bool AreSameLibrary(Library? sourceLibrary, Library targetLibrary)
    {
        if (sourceLibrary is null)
        {
            return false;
        }

        if (
            ReferenceEquals(sourceLibrary, targetLibrary)
            || (sourceLibrary.Id != 0 && sourceLibrary.Id == targetLibrary.Id)
        )
        {
            return true;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(sourceLibrary.NotUpscaledLibraryPath),
                Path.GetFullPath(targetLibrary.NotUpscaledLibraryPath),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            );
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyList<OriginalArchiveEntry> CombineEntries(
        params IEnumerable<OriginalArchiveEntry>[] sources
    )
    {
        var entries = new List<OriginalArchiveEntry>();
        var seen = new HashSet<(int ChapterId, string Path)>();
        foreach (IEnumerable<OriginalArchiveEntry> source in sources)
        {
            foreach (OriginalArchiveEntry entry in source)
            {
                if (seen.Add((entry.ChapterId, entry.Path)))
                {
                    entries.Add(entry);
                }
            }
        }

        return entries;
    }

    /// <summary>
    ///     Builds a fresh-load callback for the boundary: under the held library mutation gate it
    ///     validates that a live complete index can still be loaded for <paramref name="library" />,
    ///     then returns a complete snapshot carrying the caller's filesystem-truth entries (the
    ///     committed rows already point at the post-move paths) with the live load's current gate
    ///     versions and library metadata. Keeping the loaded metadata is what lets a later
    ///     workspace settlement apply O(changed-chapter) deltas instead of rebuilding the entry
    ///     set. A stale/incomplete live load or missing versions fail closed.
    ///     The trailing <c>WithEntries</c> is an intentional structural whole-set rebuild, not a
    ///     migratable delta fallback: the merge's committed entry list replaces the database-derived
    ///     entry set wholesale (post-move paths across many chapters at once), which no bounded
    ///     per-chapter delta can express; the live load contributes the current stamp and library
    ///     metadata and the rebuild splices the caller's list into it. This call site is enumerated
    ///     in the WithEntries architecture guard's allowed list.
    /// </summary>
    private FreshOriginalArchiveIndexLoader CreateFreshSnapshotLoader(
        Library library,
        Func<IReadOnlyList<OriginalArchiveEntry>> entriesProvider
    )
    {
        return async ct =>
        {
            await using ApplicationDbContext? snapshotContext = TryCreateFreshContext();
            OriginalArchiveIndex live = snapshotContext is null
                ? await OriginalArchiveIndex.LoadForLibraryAsync(null!, library, ct)
                : await OriginalArchiveIndex.LoadForLibraryAsync(snapshotContext, library, ct);
            if (!live.IsComplete || live.IsStale)
            {
                return live;
            }

            string? liveStaleReason = live.GetMutationStaleReason();
            if (liveStaleReason is not null)
            {
                return live;
            }

            return live.WithEntries(entriesProvider());
        };
    }

    /// <summary>
    ///     Outcome of the merge target-directory step, distinguishing whether the step published a
    ///     library mutation so workspace slots can be settled against exactly that publication.
    /// </summary>
    private enum MergeTargetDirectoryOutcome
    {
        /// <summary>The directory already existed; no mutation was published.</summary>
        AlreadyExists,

        /// <summary>
        ///     The directory was created under the session gate; the session published exactly one
        ///     mutation over the target library's configured roots.
        /// </summary>
        Created,

        /// <summary>The directory could not be created or validated; nothing was published.</summary>
        Refused,
    }

    private async Task<MergeTargetDirectoryOutcome> EnsureMergeTargetDirectoryUnderGateAsync(
        Library targetLibrary,
        string targetDirectory,
        Func<IReadOnlyList<OriginalArchiveEntry>> entriesProvider,
        LibraryIndexWorkspace indexWorkspace,
        string targetOriginalsSlot,
        CancellationToken cancellationToken
    )
    {
        if (Directory.Exists(targetDirectory))
        {
            return MergeTargetDirectoryOutcome.AlreadyExists;
        }

        if (
            string.IsNullOrWhiteSpace(targetLibrary.NotUpscaledLibraryPath)
            || !ArchiveFileSafety.IsStrictlyUnderDirectory(
                targetDirectory,
                targetLibrary.NotUpscaledLibraryPath
            )
        )
        {
            logger.LogError(
                "Refusing to create target directory {DirectoryPath}: it is not strictly inside the primary library root.",
                targetDirectory
            );
            return MergeTargetDirectoryOutcome.Refused;
        }

        string?[] roots = LibraryMutationValidation.ConfiguredRoots(targetLibrary);
        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot: null,
            freshOriginalsLoader: indexWorkspace.CreateFreshLoaderAdapter(
                targetOriginalsSlot,
                LibraryRootSet.Create(roots),
                CreateFreshSnapshotLoader(targetLibrary, entriesProvider)
            ),
            logger,
            cancellationToken
        );
        if (session is null)
        {
            return MergeTargetDirectoryOutcome.Refused;
        }

        await using (session)
        {
            ArchiveDecision decision = session.Index.Evaluate(
                targetDirectory,
                ownerChapterId: 0,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to create target directory {DirectoryPath}: {Reason}",
                    targetDirectory,
                    decision.Reason
                );
                return MergeTargetDirectoryOutcome.Refused;
            }

            if (Directory.Exists(targetDirectory))
            {
                return MergeTargetDirectoryOutcome.AlreadyExists;
            }

            session.MarkMutationStarting();
            Directory.CreateDirectory(targetDirectory);
            return MergeTargetDirectoryOutcome.Created;
        }
    }

    /// <summary>
    ///     Settles the workspace slots after the target-directory step created a directory: the
    ///     session published exactly one mutation over the target library's configured roots, so
    ///     the target slot expects every captured gate key to have advanced by one and the source
    ///     slot too when the source library is the same library (its captured roots include the
    ///     published root). Both settlements share one validation batch so no publication can land
    ///     between them; a failed settlement drops the slot and the next acquisition reloads.
    /// </summary>
    private async Task SettleAfterTargetDirectoryCreationAsync(
        LibraryIndexWorkspace indexWorkspace,
        string sourceOriginalsSlot,
        string targetOriginalsSlot,
        Library? sourceLibrary,
        Library targetLibrary,
        bool sameLibrary,
        CancellationToken cancellationToken
    )
    {
        string[] settleRoots = LibraryMutationValidation
            .ConfiguredRoots(targetLibrary)
            .Concat(
                sameLibrary && sourceLibrary is not null
                    ? LibraryMutationValidation.ConfiguredRoots(sourceLibrary)
                    : []
            )
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => root!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await using (
            LibraryMutationBatch settleBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                settleRoots,
                cancellationToken
            )
        )
        {
            bool targetSettled = await indexWorkspace.SettleAsync(
                targetOriginalsSlot,
                LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(targetLibrary)),
                null,
                settleBatch,
                cancellationToken
            );
            bool sourceSettled = true;
            if (
                sameLibrary
                && sourceLibrary is not null
                && indexWorkspace.HasSlot(sourceOriginalsSlot)
            )
            {
                sourceSettled = await indexWorkspace.SettleAsync(
                    sourceOriginalsSlot,
                    LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(sourceLibrary)),
                    null,
                    settleBatch,
                    cancellationToken
                );
            }

            if (!targetSettled || !sourceSettled)
            {
                logger.LogWarning(
                    "Could not settle the merge workspace snapshots after creating the target directory: the library mutation versions changed in an unexpected way; the affected slots will reload a fresh index on the next chapter."
                );
            }
        }
    }

    /// <summary>
    ///     Settles the workspace slots after a metadata ensure step under one validation batch over
    ///     the affected libraries' captured roots. An <c>Updated</c> ensure published exactly one
    ///     mutation over the source root, so the source slot expects that publication and — for a
    ///     same-library merge, whose target slot captured the same physical root — the target slot
    ///     expects it too; the metadata rewrite changes no entry paths, so neither delta applies.
    ///     A <c>Failed</c> ensure may still have published (the batch is marked before the write),
    ///     so both slots settle with no expected publication: an actual publication drops them
    ///     fail-closed while an unchanged baseline keeps them. Any settlement deviation drops the
    ///     slot and the next acquisition reloads fresh.
    /// </summary>
    private async Task SettleWorkspaceAfterMetadataEnsureAsync(
        LibraryIndexWorkspace indexWorkspace,
        string sourceOriginalsSlot,
        string targetOriginalsSlot,
        Library sourceLibrary,
        Library targetLibrary,
        bool sameLibrary,
        LibraryRootSet? sourcePublishedRoots,
        LibraryRootSet? targetPublishedRoots,
        CancellationToken cancellationToken
    )
    {
        string[] settleRoots = LibraryMutationValidation
            .ConfiguredRoots(sourceLibrary)
            .Concat(sameLibrary ? LibraryMutationValidation.ConfiguredRoots(targetLibrary) : [])
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => root!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await using (
            LibraryMutationBatch settleBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                settleRoots,
                cancellationToken
            )
        )
        {
            bool sourceSettled = await indexWorkspace.SettleAsync(
                sourceOriginalsSlot,
                sourcePublishedRoots,
                null,
                settleBatch,
                cancellationToken
            );
            bool targetSettled = true;
            if (sameLibrary && indexWorkspace.HasSlot(targetOriginalsSlot))
            {
                targetSettled = await indexWorkspace.SettleAsync(
                    targetOriginalsSlot,
                    targetPublishedRoots,
                    null,
                    settleBatch,
                    cancellationToken
                );
            }

            if (!sourceSettled || !targetSettled)
            {
                logger.LogWarning(
                    "Could not settle the merge workspace snapshots after the metadata ensure step: the library mutation versions changed in an unexpected way; the affected slots will reload a fresh index on the next chapter."
                );
            }
        }
    }

    /// <summary>
    ///     Settles both workspace slots after a committed chapter move under one validation batch
    ///     over the union of both libraries' captured roots, so no publication can land between the
    ///     two verifications. The move published exactly one mutation over the source and target
    ///     roots; every other captured gate key must be unchanged. The moved target path folds
    ///     into the target slot and — for a same-library merge, whose source slot protects the
    ///     union of both sides — into the source slot, each as an O(changed-chapter) delta. Any
    ///     deviation drops the slot and the next chapter's acquisition reloads fresh.
    /// </summary>
    private async Task SettleAfterChapterMoveAsync(
        LibraryIndexWorkspace indexWorkspace,
        string sourceOriginalsSlot,
        string targetOriginalsSlot,
        Library sourceLibrary,
        Library targetLibrary,
        bool sameLibrary,
        string sourceRoot,
        string targetRoot,
        ChapterMoveOperation chapterMove,
        CancellationToken cancellationToken
    )
    {
        string[] settleRoots = LibraryMutationValidation
            .ConfiguredRoots(sourceLibrary)
            .Concat(LibraryMutationValidation.ConfiguredRoots(targetLibrary))
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => root!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await using (
            LibraryMutationBatch settleBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                settleRoots,
                cancellationToken
            )
        )
        {
            bool sourceSettled = await indexWorkspace.SettleAsync(
                sourceOriginalsSlot,
                LibraryRootSet.Create([sourceRoot]),
                sameLibrary
                    ? index =>
                        index.TryReplaceChapterEntries(
                            chapterMove.Chapter.Id,
                            [chapterMove.TargetPath]
                        )
                    : index => index.TryReplaceChapterEntries(chapterMove.Chapter.Id, []),
                settleBatch,
                cancellationToken
            );
            bool targetSettled = await indexWorkspace.SettleAsync(
                targetOriginalsSlot,
                LibraryRootSet.Create([targetRoot]),
                index => index.TryAddChapterPaths(chapterMove.Chapter.Id, [chapterMove.TargetPath]),
                settleBatch,
                cancellationToken
            );
            if (!sourceSettled || !targetSettled)
            {
                logger.LogWarning(
                    "Could not settle the merge workspace snapshots after moving chapter {FileName}: the library mutation versions changed in an unexpected way; the affected slots will reload a fresh index on the next chapter.",
                    chapterMove.Chapter.FileName
                );
            }
        }
    }

    /// <summary>
    ///     Applies the primary title to a moved chapter's upscaled archive while reusing the merge
    ///     operation workspace instead of rebuilding a full original archive index per chapter. One
    ///     library mutation batch is held over the involved libraries' configured roots: the
    ///     relocation validates the supplied workspace snapshot under that gate (cross-library merges
    ///     receive an O(1) composite of both slots so the source library roots stay protected without
    ///     a reload) and reuses it when it is current, only falling back to a fresh load when it is
    ///     not. The batch publishes the relocation's single publication explicitly while still held
    ///     and that publication is settled into both slots under the same batch, so the next chapter
    ///     acquisition starts from current baselines; any version deviation fails the settlement
    ///     closed and drops the affected slot so the next acquisition reloads fresh.
    /// </summary>
    private async Task ApplyUpscaledTitleInWorkspaceAsync(
        IMangaMetadataChanger metadataChanger,
        LibraryIndexWorkspace indexWorkspace,
        string targetOriginalsSlot,
        string sourceOriginalsSlot,
        Library targetLibrary,
        Library? sourceLibrary,
        bool sameLibrary,
        Chapter chapter,
        string primaryTitle,
        string upscaledSourcePath,
        FreshOriginalArchiveIndexLoader rawTargetLoader,
        FreshOriginalArchiveIndexLoader rawSourceLoader,
        LibraryRootSet targetWorkspaceRoots,
        CancellationToken cancellationToken
    )
    {
        string[] batchRoots = BuildUpscaledApplyRoots(targetLibrary, sourceLibrary, sameLibrary);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            batchRoots,
            cancellationToken
        );
        try
        {
            OriginalArchiveIndex? protectedOriginals =
                await BuildUpscaledApplyProtectedOriginalsAsync(
                    indexWorkspace,
                    targetOriginalsSlot,
                    sourceOriginalsSlot,
                    targetLibrary,
                    sourceLibrary,
                    rawTargetLoader,
                    rawSourceLoader,
                    targetWorkspaceRoots,
                    cancellationToken
                );
            await metadataChanger.ApplyMangaTitleToUpscaledAsync(
                chapter,
                primaryTitle,
                upscaledSourcePath,
                protectedOriginals,
                batch
            );
        }
        finally
        {
            try
            {
                bool published = batch.MutationStarted;
                if (published)
                {
                    batch.PublishMutationVersion();
                }

                await SettleAfterUpscaledTitleAsync(
                    indexWorkspace,
                    targetOriginalsSlot,
                    sourceOriginalsSlot,
                    targetLibrary,
                    sourceLibrary,
                    chapter,
                    published,
                    batch,
                    cancellationToken
                );
            }
            finally
            {
                batch.Dispose();
            }
        }
    }

    private static string[] BuildUpscaledApplyRoots(
        Library targetLibrary,
        Library? sourceLibrary,
        bool sameLibrary
    )
    {
        IEnumerable<string?> roots = LibraryMutationValidation.ConfiguredRoots(targetLibrary);
        if (!sameLibrary && sourceLibrary is not null)
        {
            roots = roots.Concat(LibraryMutationValidation.ConfiguredRoots(sourceLibrary));
        }

        return roots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => root!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    ///     Builds the protected-original snapshot for an upscaled title application from the
    ///     operation workspace: each slot is acquired through the workspace (an O(1) clone while it
    ///     validates, otherwise a fresh load) and the two are combined as an O(1) composite so a
    ///     cross-library source root stays protected without reloading either library. Returns null
    ///     when no validated snapshot can be built, letting the title application fall back to its
    ///     own fail-closed fresh load.
    /// </summary>
    private static async Task<OriginalArchiveIndex?> BuildUpscaledApplyProtectedOriginalsAsync(
        LibraryIndexWorkspace indexWorkspace,
        string targetOriginalsSlot,
        string sourceOriginalsSlot,
        Library targetLibrary,
        Library? sourceLibrary,
        FreshOriginalArchiveIndexLoader rawTargetLoader,
        FreshOriginalArchiveIndexLoader rawSourceLoader,
        LibraryRootSet targetWorkspaceRoots,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex? targetOriginals = await indexWorkspace.GetOrLoadAsync(
            targetOriginalsSlot,
            targetWorkspaceRoots,
            rawTargetLoader,
            cancellationToken
        );
        if (targetOriginals is null || sourceLibrary is null)
        {
            return targetOriginals;
        }

        LibraryRootSet sourceRoots = LibraryRootSet.Create(
            LibraryMutationValidation.ConfiguredRoots(sourceLibrary)
        );
        OriginalArchiveIndex? sourceOriginals = await indexWorkspace.GetOrLoadAsync(
            sourceOriginalsSlot,
            sourceRoots,
            rawSourceLoader,
            cancellationToken
        );
        if (sourceOriginals is null)
        {
            return null;
        }

        string?[] combinedRoots = LibraryMutationValidation
            .ConfiguredRoots(targetLibrary)
            .Concat(LibraryMutationValidation.ConfiguredRoots(sourceLibrary))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(
            targetOriginals,
            sourceOriginals,
            combinedRoots
        );
        return combined.IsComplete ? combined : null;
    }

    /// <summary>
    ///     Settles both workspace slots after an upscaled title application under the still-held
    ///     batch. When the application published (marked the batch), every gate key of each slot's
    ///     configured roots advanced by exactly one (the held batch covered those roots); when it
    ///     published nothing every captured version must be unchanged. The delta is empty because
    ///     the relocation touches only the upscaled archive, never an original entry path. Any
    ///     deviation drops the slot and the next acquisition reloads fresh.
    /// </summary>
    private async Task SettleAfterUpscaledTitleAsync(
        LibraryIndexWorkspace indexWorkspace,
        string targetOriginalsSlot,
        string sourceOriginalsSlot,
        Library targetLibrary,
        Library? sourceLibrary,
        Chapter chapter,
        bool published,
        LibraryMutationBatch heldBatch,
        CancellationToken cancellationToken
    )
    {
        LibraryRootSet? targetExpected = published
            ? LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(targetLibrary))
            : null;
        LibraryRootSet? sourceExpected =
            published && sourceLibrary is not null
                ? LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(sourceLibrary))
                : null;
        bool targetSettled = await indexWorkspace.SettleAsync(
            targetOriginalsSlot,
            targetExpected,
            null,
            heldBatch,
            cancellationToken
        );
        bool sourceSettled = true;
        if (indexWorkspace.HasSlot(sourceOriginalsSlot))
        {
            sourceSettled = await indexWorkspace.SettleAsync(
                sourceOriginalsSlot,
                sourceExpected,
                null,
                heldBatch,
                cancellationToken
            );
        }

        if (!targetSettled || !sourceSettled)
        {
            logger.LogWarning(
                "Could not settle the merge workspace snapshots after applying the title to upscaled chapter {FileName}: the library mutation versions changed in an unexpected way; the affected slots will reload a fresh index on the next chapter.",
                chapter.FileName
            );
        }
    }

    private async Task<bool> DeleteEmptyDirectoryUnderGateAsync(
        LibraryIndexWorkspace indexWorkspace,
        string slotKey,
        Library library,
        string directory,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        if (!EmptyDirectoryCleanup.IsDeletableEmptyDirectory(directory, roots))
        {
            return false;
        }

        LibraryMutationSession? session = await AcquireLibrarySessionAsync(
            indexWorkspace,
            slotKey,
            library,
            cancellationToken
        );
        if (session is null)
        {
            return false;
        }

        bool deleted;
        await using (session)
        {
            ArchiveDecision decision = session.Index.Evaluate(
                directory,
                ownerChapterId: 0,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogWarning(
                    "Preserving empty source directory {DirectoryPath}: {Reason}",
                    directory,
                    decision.Reason
                );
                return false;
            }

            deleted = EmptyDirectoryCleanup.DeleteIfEmpty(
                directory,
                logger,
                roots,
                session.MarkMutationStarting
            );
        }

        if (session.Batch.MutationVersionPublished)
        {
            bool settled = await indexWorkspace.SettleAsync(
                slotKey,
                LibraryRootSet.Create(roots),
                null,
                null,
                cancellationToken
            );
            if (!settled)
            {
                logger.LogWarning(
                    "Could not settle the merge workspace slot after cleaning empty source directory {DirectoryPath}; the next acquisition will reload a fresh index.",
                    directory
                );
            }
        }

        return deleted;
    }

    private async Task DeleteEmptySubfoldersUnderGateAsync(
        LibraryIndexWorkspace indexWorkspace,
        string slotKey,
        Library library,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        string[] rootsWithEmptySubfolders = roots
            .Where(root =>
                !string.IsNullOrWhiteSpace(root)
                && EmptyDirectoryCleanup.HasEmptySubdirectoryToDelete(root, roots)
            )
            .Select(root => root!)
            .ToArray();
        if (rootsWithEmptySubfolders.Length == 0)
        {
            return;
        }

        LibraryMutationSession? session = await AcquireLibrarySessionAsync(
            indexWorkspace,
            slotKey,
            library,
            cancellationToken
        );
        if (session is null)
        {
            return;
        }

        await using (session)
        {
            foreach (string root in rootsWithEmptySubfolders)
            {
                ArchiveDecision decision = session.Index.Evaluate(
                    root,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                if (decision.Action != ArchiveMutationDecision.Proceed)
                {
                    logger.LogWarning(
                        "Preserving empty subdirectories under library root {LibraryRoot}: {Reason}",
                        root,
                        decision.Reason
                    );
                    continue;
                }

                EmptyDirectoryCleanup.DeleteEmptySubdirectories(
                    root,
                    logger,
                    roots,
                    session.MarkMutationStarting
                );
            }
        }

        if (session.Batch.MutationVersionPublished)
        {
            bool settled = await indexWorkspace.SettleAsync(
                slotKey,
                LibraryRootSet.Create(roots),
                null,
                null,
                cancellationToken
            );
            if (!settled)
            {
                logger.LogWarning(
                    "Could not settle the merge workspace slot after cleaning empty subdirectories for library {LibraryId}; the next acquisition will reload a fresh index.",
                    library.Id
                );
            }
        }
    }

    private async Task<LibraryMutationSession?> AcquireLibrarySessionAsync(
        LibraryIndexWorkspace indexWorkspace,
        string slotKey,
        Library library,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        return await LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot: null,
            freshOriginalsLoader: indexWorkspace.CreateFreshLoaderAdapter(
                slotKey,
                LibraryRootSet.Create(roots),
                ct => LoadFreshOriginalArchiveIndexAsync(library, ct)
            ),
            logger,
            cancellationToken
        );
    }

    private List<string> GetTitlesToTransfer(Manga sourceManga, Manga targetManga)
    {
        // Use a HashSet to avoid dupes
        var titlesToTransfer = new HashSet<string>(StringComparer.Ordinal);

        static bool ContainsTitle(IEnumerable<MangaAlternativeTitle> titles, string title)
        {
            return titles.Any(t => string.Equals(t.Title, title, StringComparison.Ordinal));
        }

        // Add source primary title if it isn't the same as target primary title and not already present in target's other titles
        if (
            !string.IsNullOrWhiteSpace(sourceManga.PrimaryTitle)
            && !string.Equals(
                sourceManga.PrimaryTitle,
                targetManga.PrimaryTitle,
                StringComparison.Ordinal
            )
            && !ContainsTitle(targetManga.OtherTitles, sourceManga.PrimaryTitle)
        )
        {
            titlesToTransfer.Add(sourceManga.PrimaryTitle);
        }

        // Collect other titles that should be transferred (not already in target, globally unique)
        foreach (var title in sourceManga.OtherTitles)
        {
            if (
                !string.IsNullOrWhiteSpace(title.Title)
                && !string.Equals(title.Title, targetManga.PrimaryTitle, StringComparison.Ordinal)
                && !ContainsTitle(targetManga.OtherTitles, title.Title)
            )
            {
                titlesToTransfer.Add(title.Title);
            }
        }

        return titlesToTransfer.ToList();
    }

    private async Task<MergePreflightPlan> EvaluateMergePreflightAsync(
        Manga primary,
        IReadOnlyList<Manga> activeSourceMangas,
        IReadOnlyDictionary<int, OriginalArchiveIndex> indexes,
        CancellationToken cancellationToken
    )
    {
        var sourcePlans = new List<SourceMergePlan>();
        Library? primaryLibrary = primary.Library;
        if (primaryLibrary is null)
        {
            return new MergePreflightPlan(
                sourcePlans,
                null,
                new MergePlanningRefusal(
                    MergePlanningRefusalKind.TargetRootUnavailable,
                    primary.Id,
                    primary.PrimaryTitle,
                    primary.LibraryId,
                    0,
                    null,
                    null,
                    null
                ),
                primary
            );
        }

        LibraryRootEvaluation primaryRoots = await EvaluateLibraryRootsAsync(
            primaryLibrary,
            cancellationToken
        );
        if (!primaryRoots.Succeeded)
        {
            return new MergePreflightPlan(
                sourcePlans,
                primaryLibrary,
                new MergePlanningRefusal(
                    primaryRoots.Aliased
                        ? MergePlanningRefusalKind.TargetRootAliased
                        : MergePlanningRefusalKind.TargetRootUnavailable,
                    primary.Id,
                    primary.PrimaryTitle,
                    primaryLibrary.Id,
                    0,
                    primaryLibrary.NotUpscaledLibraryPath,
                    null,
                    primaryRoots.Reason
                ),
                primary
            );
        }

        if (!indexes.TryGetValue(primaryLibrary.Id, out OriginalArchiveIndex? primaryOriginals))
        {
            return new MergePreflightPlan(
                sourcePlans,
                primaryLibrary,
                new MergePlanningRefusal(
                    MergePlanningRefusalKind.TargetRootUnavailable,
                    primary.Id,
                    primary.PrimaryTitle,
                    primaryLibrary.Id,
                    0,
                    primaryLibrary.NotUpscaledLibraryPath,
                    null,
                    "the target library original archive index is unavailable"
                ),
                primary
            );
        }

        foreach (Manga manga in activeSourceMangas)
        {
            var sourcePlan = new SourceMergePlan { Manga = manga };
            sourcePlans.Add(sourcePlan);

            if (manga.Library == null)
            {
                sourcePlan.NoLibrary = true;
                continue;
            }

            LibraryRootEvaluation sourceRoots = await EvaluateLibraryRootsAsync(
                manga.Library,
                cancellationToken
            );
            if (!sourceRoots.Succeeded)
            {
                sourcePlan.SkipManga = true;
                sourcePlan.Failure = new MergePlanningRefusal(
                    sourceRoots.Aliased
                        ? MergePlanningRefusalKind.SourceRootAliased
                        : MergePlanningRefusalKind.SourceRootUnavailable,
                    manga.Id,
                    manga.PrimaryTitle,
                    manga.Library.Id,
                    0,
                    manga.Library.NotUpscaledLibraryPath,
                    null,
                    sourceRoots.Reason
                );
                continue;
            }

            bool sameLibraryAsPrimary =
                ReferenceEquals(manga.Library, primaryLibrary)
                || (manga.Library.Id != 0 && manga.Library.Id == primaryLibrary.Id);
            if (!sameLibraryAsPrimary)
            {
                CrossLibraryRootEvaluation crossRoots = await EvaluateCrossLibraryRootsAsync(
                    manga.Library,
                    primaryLibrary,
                    cancellationToken
                );
                if (!crossRoots.Succeeded)
                {
                    sourcePlan.SkipManga = true;
                    sourcePlan.Failure = new MergePlanningRefusal(
                        MergePlanningRefusalKind.SourceCrossLibraryRootsAliased,
                        manga.Id,
                        manga.PrimaryTitle,
                        manga.Library.Id,
                        primaryLibrary.Id,
                        crossRoots.SourceRoot,
                        crossRoots.TargetRoot,
                        crossRoots.Reason
                    );
                    continue;
                }
            }

            foreach (var chapter in manga.Chapters)
            {
                var chapterPlan = new SourceChapterPlan { Chapter = chapter };
                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        chapter,
                        manga.Library.NotUpscaledLibraryPath,
                        out string chapterPath,
                        out string sourcePathError
                    )
                )
                {
                    chapterPlan.PreSkip = ChapterPreSkipKind.SourcePathUnresolved;
                    chapterPlan.SourcePathError = sourcePathError;
                    sourcePlan.Chapters.Add(chapterPlan);
                    continue;
                }

                chapterPlan.SourcePath = chapterPath;
                if (!File.Exists(chapterPath))
                {
                    chapterPlan.PreSkip = ChapterPreSkipKind.SourceMissing;
                    sourcePlan.Chapters.Add(chapterPlan);
                    continue;
                }

                string targetRelativePath = ChapterArchivePath.Relative(
                    primary.PrimaryTitle!,
                    chapter.FileName
                );
                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        primaryLibrary.NotUpscaledLibraryPath,
                        targetRelativePath,
                        out string targetPath,
                        out string targetPathError
                    )
                )
                {
                    chapterPlan.TargetPathError = targetPathError;
                }
                else
                {
                    chapterPlan.TargetPath = targetPath;
                    chapterPlan.TargetExists = File.Exists(targetPath);
                }

                sourcePlan.Chapters.Add(chapterPlan);
            }

            OriginalArchiveIndex sourceOriginals = sameLibraryAsPrimary
                ? primaryOriginals
                : indexes[manga.Library.Id];
            sourcePlan.SourceOriginals = sourceOriginals;
            foreach (var chapterPlan in sourcePlan.Chapters)
            {
                if (chapterPlan.PreSkip != ChapterPreSkipKind.None)
                {
                    continue;
                }

                string chapterPath = chapterPlan.SourcePath!;
                ArchiveDecision sourceDecision = sourceOriginals.Evaluate(
                    chapterPath,
                    chapterPlan.Chapter.Id,
                    operationTargetsOwnOriginal: true,
                    NullLogger.Instance
                );
                chapterPlan.SourceDecision = sourceDecision;
                if (
                    sourceDecision.Action == ArchiveMutationDecision.Proceed
                    && chapterPlan.TargetPath is string targetPath
                )
                {
                    chapterPlan.TargetPrimaryDecision = primaryOriginals.Evaluate(
                        targetPath,
                        chapterPlan.Chapter.Id,
                        operationTargetsOwnOriginal: false,
                        NullLogger.Instance
                    );
                    chapterPlan.TargetSourceDecision = sourceOriginals.Evaluate(
                        targetPath,
                        chapterPlan.Chapter.Id,
                        operationTargetsOwnOriginal: false,
                        NullLogger.Instance
                    );
                }
            }
        }

        return new MergePreflightPlan(sourcePlans, primaryLibrary, null, primary);
    }

    private void LogMergePlanningRefusal(MergePlanningRefusal refusal)
    {
        string role = refusal.Kind
            is MergePlanningRefusalKind.TargetRootAliased
                or MergePlanningRefusalKind.TargetRootUnavailable
            ? "target"
            : "source";
        switch (refusal.Kind)
        {
            case MergePlanningRefusalKind.TargetRootAliased:
            case MergePlanningRefusalKind.SourceRootAliased:
                logger.LogError(
                    "Refusing to merge {Role} manga {MangaId} ({Title}): library {LibraryId} has equal, aliased or unavailable roots: {Reason}. No files or database rows were changed.",
                    role,
                    refusal.MangaId,
                    refusal.MangaTitle,
                    refusal.LibraryId,
                    refusal.Reason
                );
                break;
            case MergePlanningRefusalKind.TargetRootUnavailable:
            case MergePlanningRefusalKind.SourceRootUnavailable:
                logger.LogError(
                    "Refusing to merge {Role} manga {MangaId} ({Title}): library {LibraryId} not-upscaled root '{Root}' is not configured or unavailable. No files or database rows were changed.",
                    role,
                    refusal.MangaId,
                    refusal.MangaTitle,
                    refusal.LibraryId,
                    refusal.Root
                );
                break;
            case MergePlanningRefusalKind.SourceCrossLibraryRootsAliased:
                logger.LogError(
                    "Refusing to merge source manga {MangaId} ({PrimaryTitle}): source library {SourceLibraryId} and target library {TargetLibraryId} roots alias or are unavailable ('{SourceRoot}' vs '{TargetRoot}'): {Reason}. Skipping this source and leaving its files untouched.",
                    refusal.MangaId,
                    refusal.MangaTitle,
                    refusal.LibraryId,
                    refusal.OtherLibraryId,
                    refusal.Root,
                    refusal.OtherRoot,
                    refusal.Reason
                );
                break;
        }
    }

    private static async Task<LibraryRootEvaluation> EvaluateLibraryRootsAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        if (!string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            ArchiveDecision decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
                NullLogger.Instance,
                cancellationToken
            );
            return decision.Action != ArchiveMutationDecision.Proceed
                ? new LibraryRootEvaluation(false, true, decision.Reason)
                : new LibraryRootEvaluation(true, false, null);
        }

        if (
            string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
            || !Directory.Exists(library.NotUpscaledLibraryPath)
        )
        {
            return new LibraryRootEvaluation(false, false, null);
        }

        return new LibraryRootEvaluation(true, false, null);
    }

    private static async Task<CrossLibraryRootEvaluation> EvaluateCrossLibraryRootsAsync(
        Library sourceLibrary,
        Library targetLibrary,
        CancellationToken cancellationToken
    )
    {
        var sourceRoots = new List<string> { sourceLibrary.NotUpscaledLibraryPath };
        if (!string.IsNullOrWhiteSpace(sourceLibrary.UpscaledLibraryPath))
        {
            sourceRoots.Add(sourceLibrary.UpscaledLibraryPath);
        }

        var targetRoots = new List<string> { targetLibrary.NotUpscaledLibraryPath };
        if (!string.IsNullOrWhiteSpace(targetLibrary.UpscaledLibraryPath))
        {
            targetRoots.Add(targetLibrary.UpscaledLibraryPath);
        }

        foreach (string sourceRoot in sourceRoots)
        {
            foreach (string targetRoot in targetRoots)
            {
                ArchiveDecision decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                    sourceRoot,
                    targetRoot,
                    NullLogger.Instance,
                    cancellationToken
                );
                if (decision.Action != ArchiveMutationDecision.Proceed)
                {
                    return new CrossLibraryRootEvaluation(
                        false,
                        sourceRoot,
                        targetRoot,
                        decision.Reason
                    );
                }
            }
        }

        return new CrossLibraryRootEvaluation(true, null, null, null);
    }

    private static async Task<Manga?> LoadFreshMangaForPlanningAsync(
        ApplicationDbContext queryContext,
        int mangaId,
        CancellationToken cancellationToken
    )
    {
        return await queryContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
    }

    private sealed record MergeCommitData(
        Manga Primary,
        IReadOnlyList<Chapter> Chapters,
        IReadOnlyList<MangaAlternativeTitle> Titles,
        bool CreatedAtFromReadBack
    );

    /// <summary>
    ///     Forced commit revalidation and guarded write on a dedicated fresh context inside one
    ///     serializable transaction. Returns null after logging when a fresh context is unavailable
    ///     (nothing is mutated). Throws after rollback when the fresh rows no longer match the plan,
    ///     on a row-guard refusal or on a pre-commit database failure. Once the transaction commits,
    ///     the mutation version is published while the batch is held before any post-commit
    ///     read-back, and nothing after the commit may throw: the read-back runs with no
    ///     cancellation token and falls back to the planned committed values on failure.
    /// </summary>
    private async Task<MergeCommitData?> CommitMergeToFreshContextAsync(
        Manga primaryPlan,
        IReadOnlyList<MergeOperation> mergeOperations,
        IReadOnlyList<Manga> mangasToRemove,
        LibraryMutationBatch batch,
        CancellationToken cancellationToken
    )
    {
        ApplicationDbContext? freshContext = TryCreateFreshContext();
        if (freshContext is null)
        {
            logger.LogError(
                "Refusing to commit the merge into manga {MangaId} ({PrimaryTitle}): a fresh database context is unavailable for the commit revalidation. No files or database rows were changed.",
                primaryPlan.Id,
                primaryPlan.PrimaryTitle
            );
            return null;
        }

        await using ApplicationDbContext writeContext = freshContext;
        await using IDbContextTransaction transaction =
            await writeContext.Database.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken
            );
        DateTime commitTimestamp = DateTime.UtcNow;
        string? refusalReason = null;
        try
        {
            refusalReason = await ValidateMergeCommitRowsAsync(
                writeContext,
                primaryPlan,
                mergeOperations,
                deletionMarkers,
                cancellationToken
            );
            if (refusalReason is null)
            {
                DateTime now = commitTimestamp;
                foreach (MergeOperation operation in mergeOperations)
                {
                    foreach (ChapterMoveOperation chapterMove in operation.ChapterMoves)
                    {
                        Chapter planChapter = chapterMove.Chapter;
                        int expectedOldMangaId = operation.SourceManga.Id;
                        string expectedFileName = planChapter.FileName;
                        string expectedOldRelativePath = planChapter.RelativePath;
                        bool expectedIsUpscaled = planChapter.IsUpscaled;
                        int? expectedProfileId = planChapter.UpscalerProfileId;
                        int chapterId = planChapter.Id;
                        string newRelativePath = chapterMove.NewRelativePath;
                        int affected = await writeContext
                            .Chapters.Where(c =>
                                c.Id == chapterId
                                && c.MangaId == expectedOldMangaId
                                && c.FileName == expectedFileName
                                && c.RelativePath == expectedOldRelativePath
                                && c.IsUpscaled == expectedIsUpscaled
                                && c.UpscalerProfileId == expectedProfileId
                            )
                            .ExecuteUpdateAsync(
                                setters =>
                                    setters
                                        .SetProperty(c => c.MangaId, primaryPlan.Id)
                                        .SetProperty(c => c.RelativePath, newRelativePath)
                                        .SetProperty(c => c.ModifiedAt, now),
                                cancellationToken
                            );
                        if (affected != 1)
                        {
                            throw new InvalidOperationException(
                                $"Refusing to commit the merge: chapter row {chapterId} changed before it could be moved to manga {primaryPlan.Id}."
                            );
                        }
                    }
                }

                var targetTitles = new HashSet<string>(
                    primaryPlan.OtherTitles.Select(title => title.Title),
                    StringComparer.Ordinal
                );
                foreach (Manga sourceManga in mangasToRemove)
                {
                    MergeOperation? operation = mergeOperations.FirstOrDefault(candidate =>
                        candidate.SourceManga.Id == sourceManga.Id
                    );
                    if (operation is null)
                    {
                        continue;
                    }

                    foreach (MangaAlternativeTitle title in sourceManga.OtherTitles)
                    {
                        string titleText = title.Title;
                        int deletedTitle = await writeContext
                            .MangaAlternativeTitles.Where(t =>
                                t.MangaId == sourceManga.Id && t.Title == titleText
                            )
                            .ExecuteDeleteAsync(cancellationToken);
                        if (deletedTitle != 1)
                        {
                            throw new InvalidOperationException(
                                $"Refusing to commit the merge: alternative title '{titleText}' of manga {sourceManga.Id} changed before it could be removed."
                            );
                        }
                    }

                    int expectedSourceLibraryId = sourceManga.LibraryId;
                    string expectedSourceTitle = sourceManga.PrimaryTitle;
                    int sourceMangaId = sourceManga.Id;
                    int deletedManga = await writeContext
                        .MangaSeries.Where(m =>
                            m.Id == sourceMangaId
                            && m.LibraryId == expectedSourceLibraryId
                            && m.PrimaryTitle == expectedSourceTitle
                        )
                        .ExecuteDeleteAsync(cancellationToken);
                    if (deletedManga != 1)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to commit the merge: source manga row {sourceMangaId} changed before it could be removed."
                        );
                    }

                    foreach (string titleText in operation.TitlesToTransfer)
                    {
                        if (!targetTitles.Add(titleText))
                        {
                            continue;
                        }

                        writeContext.MangaAlternativeTitles.Add(
                            new MangaAlternativeTitle
                            {
                                Title = titleText,
                                MangaId = primaryPlan.Id,
                            }
                        );
                    }
                }

                await writeContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch
            {
                // Preserve the original failure; the transaction is disposed/rolled back by the
                // provider when the connection state is reset.
            }

            logger.LogError(ex, "Database transaction failed during manga merge. Rolling back.");
            throw;
        }

        if (refusalReason is not null)
        {
            logger.LogError(
                "Refusing to commit the merge into manga {MangaId} ({PrimaryTitle}): a database row changed after planning ({Reason}). No files or database rows were changed.",
                primaryPlan.Id,
                primaryPlan.PrimaryTitle,
                refusalReason
            );
            throw new InvalidOperationException(
                $"Refusing to commit the merge into manga {primaryPlan.Id} ({primaryPlan.PrimaryTitle}): a database row changed after planning ({refusalReason})."
            );
        }

        // The transaction is committed: publish the single mutation version while the batch still
        // holds every affected library gate, before any post-commit read-back, so a read-back
        // failure or cancellation can never leave the committed transaction unpublished. A
        // publication failure after the commit must not abort the committed file operations.
        try
        {
            batch.PublishMutationVersion();
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to publish the library mutation version after committing the merge into manga {MangaId} ({PrimaryTitle}). The committed merge is kept and the file operations continue.",
                primaryPlan.Id,
                primaryPlan.PrimaryTitle
            );
        }

        bool readBackFailed = false;
        if (AfterDatabaseCommitForTests is not null)
        {
            try
            {
                await AfterDatabaseCommitForTests(CancellationToken.None);
            }
            catch (Exception ex)
            {
                readBackFailed = true;
                logger.LogWarning(
                    ex,
                    "Post-commit hook failed for the merge into manga {MangaId} ({PrimaryTitle}). Mapping the planned committed values instead of reading the rows back.",
                    primaryPlan.Id,
                    primaryPlan.PrimaryTitle
                );
            }
        }

        if (!readBackFailed)
        {
            try
            {
                Manga committedPrimary = await writeContext
                    .MangaSeries.AsNoTracking()
                    .SingleAsync(m => m.Id == primaryPlan.Id, CancellationToken.None);
                List<Chapter> committedChapters = await writeContext
                    .Chapters.AsNoTracking()
                    .Where(c => c.MangaId == primaryPlan.Id)
                    .ToListAsync(CancellationToken.None);
                List<MangaAlternativeTitle> committedTitles = await writeContext
                    .MangaAlternativeTitles.AsNoTracking()
                    .Where(t => t.MangaId == primaryPlan.Id)
                    .ToListAsync(CancellationToken.None);
                return new MergeCommitData(
                    committedPrimary,
                    committedChapters,
                    committedTitles,
                    CreatedAtFromReadBack: true
                );
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not read back the committed merge rows for manga {MangaId} ({PrimaryTitle}); mapping the planned committed values instead.",
                    primaryPlan.Id,
                    primaryPlan.PrimaryTitle
                );
            }
        }

        return BuildPlannedCommitData(primaryPlan, mergeOperations, commitTimestamp);
    }

    /// <summary>
    ///     Reconstructs the expected committed merge state from the validated plan and the applied
    ///     move operations, used to map the caller graph when the post-commit read-back fails.
    ///     Newly transferred alternative titles have no known database identifier here; their
    ///     generated ids are left at zero.
    /// </summary>
    private static MergeCommitData BuildPlannedCommitData(
        Manga primaryPlan,
        IReadOnlyList<MergeOperation> mergeOperations,
        DateTime commitTimestamp
    )
    {
        var committedChapters = new List<Chapter>(primaryPlan.Chapters.Count);
        foreach (Chapter chapter in primaryPlan.Chapters)
        {
            committedChapters.Add(
                new Chapter
                {
                    Id = chapter.Id,
                    Manga = primaryPlan,
                    MangaId = primaryPlan.Id,
                    FileName = chapter.FileName,
                    RelativePath = chapter.RelativePath,
                    IsUpscaled = chapter.IsUpscaled,
                    UpscalerProfileId = chapter.UpscalerProfileId,
                    CreatedAt = chapter.CreatedAt,
                    ModifiedAt = chapter.ModifiedAt,
                }
            );
        }

        var targetTitles = new HashSet<string>(
            primaryPlan.OtherTitles.Select(title => title.Title),
            StringComparer.Ordinal
        );
        var committedTitles = new List<MangaAlternativeTitle>(primaryPlan.OtherTitles.Count);
        foreach (MangaAlternativeTitle title in primaryPlan.OtherTitles)
        {
            committedTitles.Add(
                new MangaAlternativeTitle
                {
                    Title = title.Title,
                    Manga = primaryPlan,
                    MangaId = primaryPlan.Id,
                }
            );
        }

        foreach (MergeOperation operation in mergeOperations)
        {
            foreach (ChapterMoveOperation move in operation.ChapterMoves)
            {
                Chapter sourceChapter = move.Chapter;
                committedChapters.Add(
                    new Chapter
                    {
                        Id = sourceChapter.Id,
                        Manga = primaryPlan,
                        MangaId = primaryPlan.Id,
                        FileName = sourceChapter.FileName,
                        RelativePath = move.NewRelativePath,
                        IsUpscaled = sourceChapter.IsUpscaled,
                        UpscalerProfileId = sourceChapter.UpscalerProfileId,
                        CreatedAt = sourceChapter.CreatedAt,
                        ModifiedAt = commitTimestamp,
                    }
                );
            }

            foreach (string titleText in operation.TitlesToTransfer)
            {
                if (!targetTitles.Add(titleText))
                {
                    continue;
                }

                committedTitles.Add(
                    new MangaAlternativeTitle
                    {
                        Title = titleText,
                        Manga = primaryPlan,
                        MangaId = primaryPlan.Id,
                        CreatedAt = default,
                    }
                );
            }
        }

        return new MergeCommitData(
            primaryPlan,
            committedChapters,
            committedTitles,
            CreatedAtFromReadBack: false
        );
    }

    private static async Task<string?> ValidateMergeCommitRowsAsync(
        ApplicationDbContext writeContext,
        Manga primaryPlan,
        IReadOnlyList<MergeOperation> mergeOperations,
        IDeletionMarkerQuery? deletionMarkers,
        CancellationToken cancellationToken
    )
    {
        if (primaryPlan.Library is null)
        {
            return "the target library could not be resolved for the merge plan";
        }

        var expectedLibraries = new Dictionary<int, string?[]>();
        expectedLibraries[primaryPlan.Library.Id] = LibraryMutationValidation.ConfiguredRoots(
            primaryPlan.Library
        );
        foreach (MergeOperation operation in mergeOperations)
        {
            Library? sourceLibrary = operation.SourceManga.Library;
            if (sourceLibrary is null)
            {
                continue;
            }

            string?[] sourceRoots = LibraryMutationValidation.ConfiguredRoots(sourceLibrary);
            if (
                expectedLibraries.TryGetValue(sourceLibrary.Id, out string?[]? existingRoots)
                && !existingRoots.SequenceEqual(sourceRoots, StringComparer.Ordinal)
            )
            {
                return $"library {sourceLibrary.Id} roots differ within the merge plan";
            }

            expectedLibraries[sourceLibrary.Id] = sourceRoots;
        }

        foreach (var expectedLibrary in expectedLibraries)
        {
            Library? libraryRow = await writeContext
                .Libraries.AsNoTracking()
                .FirstOrDefaultAsync(
                    library => library.Id == expectedLibrary.Key,
                    cancellationToken
                );
            if (libraryRow is null)
            {
                return $"library {expectedLibrary.Key} no longer exists";
            }

            if (
                !LibraryMutationValidation
                    .ConfiguredRoots(libraryRow)
                    .SequenceEqual(expectedLibrary.Value, StringComparer.Ordinal)
            )
            {
                return $"library {expectedLibrary.Key} configured roots changed";
            }
        }

        // A deletion in progress owns these rows and files: refuse the commit rather than race a
        // concurrent deletion of the target or any participant. The marker may reference a manga
        // directly or a chapter of one of the participants. This runs under the library batch and
        // the serializable transaction, so a deletion that started after planning is still caught
        // before any row changes.
        List<int> participantMangaIds = [primaryPlan.Id];
        participantMangaIds.AddRange(mergeOperations.Select(operation => operation.SourceManga.Id));
        List<int> participantChapterIds = await writeContext
            .Chapters.AsNoTracking()
            .Where(c => participantMangaIds.Contains(c.MangaId))
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);
        bool deletionMarkerActive =
            deletionMarkers is not null
            && (
                participantMangaIds.Any(deletionMarkers.IsMangaMarkedForDeletion)
                || participantChapterIds.Any(deletionMarkers.IsChapterMarkedForDeletion)
            );
        if (deletionMarkerActive)
        {
            return "a deletion is in progress for the merge target or one of its participants";
        }

        Manga? primaryRow = await writeContext
            .MangaSeries.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == primaryPlan.Id, cancellationToken);
        if (primaryRow is null)
        {
            return $"primary manga {primaryPlan.Id} no longer exists";
        }

        if (primaryRow.LibraryId != primaryPlan.LibraryId)
        {
            return $"primary manga {primaryPlan.Id} changed library";
        }

        if (
            !string.Equals(
                primaryRow.PrimaryTitle,
                primaryPlan.PrimaryTitle,
                StringComparison.Ordinal
            )
        )
        {
            return $"primary manga {primaryPlan.Id} title changed";
        }

        List<MangaAlternativeTitle> primaryTitles = await writeContext
            .MangaAlternativeTitles.AsNoTracking()
            .Where(title => title.MangaId == primaryPlan.Id)
            .ToListAsync(cancellationToken);
        var expectedPrimaryTitles = primaryPlan
            .OtherTitles.Select(title => title.Title)
            .ToHashSet(StringComparer.Ordinal);
        if (
            primaryTitles.Count != expectedPrimaryTitles.Count
            || primaryTitles.Any(title => !expectedPrimaryTitles.Contains(title.Title))
        )
        {
            return $"alternative titles of primary manga {primaryPlan.Id} changed";
        }

        var transferTitles = mergeOperations
            .SelectMany(operation => operation.TitlesToTransfer)
            .ToHashSet(StringComparer.Ordinal);
        if (primaryTitles.Any(title => transferTitles.Contains(title.Title)))
        {
            return $"primary manga {primaryPlan.Id} already has a title that would be transferred";
        }

        foreach (MergeOperation operation in mergeOperations)
        {
            Manga sourcePlan = operation.SourceManga;
            Manga? sourceRow = await writeContext
                .MangaSeries.AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == sourcePlan.Id, cancellationToken);
            if (sourceRow is null)
            {
                return $"source manga {sourcePlan.Id} no longer exists";
            }

            if (sourceRow.LibraryId != sourcePlan.LibraryId)
            {
                return $"source manga {sourcePlan.Id} changed library";
            }

            if (
                !string.Equals(
                    sourceRow.PrimaryTitle,
                    sourcePlan.PrimaryTitle,
                    StringComparison.Ordinal
                )
            )
            {
                return $"source manga {sourcePlan.Id} title changed";
            }

            List<Chapter> sourceChapters = await writeContext
                .Chapters.AsNoTracking()
                .Where(c => c.MangaId == sourcePlan.Id)
                .ToListAsync(cancellationToken);
            if (sourceChapters.Count != sourcePlan.Chapters.Count)
            {
                return $"chapters of source manga {sourcePlan.Id} changed";
            }

            foreach (Chapter planChapter in sourcePlan.Chapters)
            {
                Chapter? sourceChapter = sourceChapters.FirstOrDefault(c => c.Id == planChapter.Id);
                if (
                    sourceChapter is null
                    || sourceChapter.MangaId != sourcePlan.Id
                    || !string.Equals(
                        sourceChapter.FileName,
                        planChapter.FileName,
                        StringComparison.Ordinal
                    )
                    || !string.Equals(
                        sourceChapter.RelativePath,
                        planChapter.RelativePath,
                        StringComparison.Ordinal
                    )
                    || sourceChapter.IsUpscaled != planChapter.IsUpscaled
                    || sourceChapter.UpscalerProfileId != planChapter.UpscalerProfileId
                )
                {
                    return $"chapter row {planChapter.Id} of source manga {sourcePlan.Id} changed";
                }
            }

            List<MangaAlternativeTitle> sourceTitles = await writeContext
                .MangaAlternativeTitles.AsNoTracking()
                .Where(title => title.MangaId == sourcePlan.Id)
                .ToListAsync(cancellationToken);
            var expectedSourceTitles = sourcePlan
                .OtherTitles.Select(title => title.Title)
                .ToHashSet(StringComparer.Ordinal);
            if (
                sourceTitles.Count != expectedSourceTitles.Count
                || sourceTitles.Any(title => !expectedSourceTitles.Contains(title.Title))
            )
            {
                return $"alternative titles of source manga {sourcePlan.Id} changed";
            }
        }

        return null;
    }

    private void MapCommittedMergeToCallerGraph(
        MergeCommitData commit,
        Manga callerPrimary,
        IReadOnlyList<Manga> callerSourceCandidates,
        IReadOnlyList<MergeOperation> mergeOperations
    )
    {
        BeforeMapCommittedMergeToCallerGraphForTests?.Invoke();
        var callerChapters = new Dictionary<int, Chapter>();
        foreach (EntityEntry<Chapter> entry in dbContext.ChangeTracker.Entries<Chapter>().ToList())
        {
            if (entry.Entity.Id != 0)
            {
                callerChapters[entry.Entity.Id] = entry.Entity;
            }
        }

        foreach (Chapter chapter in callerPrimary.Chapters)
        {
            if (chapter.Id != 0)
            {
                callerChapters.TryAdd(chapter.Id, chapter);
            }
        }

        foreach (Manga source in callerSourceCandidates)
        {
            foreach (Chapter chapter in source.Chapters)
            {
                if (chapter.Id != 0)
                {
                    callerChapters.TryAdd(chapter.Id, chapter);
                }
            }
        }

        var callerMangas = new Dictionary<int, Manga>();
        foreach (EntityEntry<Manga> entry in dbContext.ChangeTracker.Entries<Manga>().ToList())
        {
            callerMangas[entry.Entity.Id] = entry.Entity;
        }

        callerMangas[callerPrimary.Id] = callerPrimary;
        foreach (Manga source in callerSourceCandidates)
        {
            callerMangas.TryAdd(source.Id, source);
        }

        // The merge transaction never updates the primary manga row itself, so its properties and
        // any pending edits on the caller's entity (PrimaryTitle, LibraryId, ModifiedAt, Author,
        // ...) are left untouched; applying committed values here would clear edits the merge did
        // not supersede.
        var movedChapterIds = mergeOperations
            .SelectMany(operation => operation.ChapterMoves)
            .Select(move => move.Chapter.Id)
            .ToHashSet();

        var committedChapters = new List<Chapter>(commit.Chapters.Count);
        foreach (Chapter committedChapter in commit.Chapters.OrderBy(chapter => chapter.Id))
        {
            if (!callerChapters.TryGetValue(committedChapter.Id, out Chapter? chapter))
            {
                chapter = new Chapter
                {
                    Id = committedChapter.Id,
                    Manga = callerPrimary,
                    MangaId = callerPrimary.Id,
                    FileName = committedChapter.FileName,
                    RelativePath = committedChapter.RelativePath,
                    IsUpscaled = committedChapter.IsUpscaled,
                    UpscalerProfileId = committedChapter.UpscalerProfileId,
                    CreatedAt = committedChapter.CreatedAt,
                    ModifiedAt = committedChapter.ModifiedAt,
                };
                callerChapters[chapter.Id] = chapter;
                if (chapter.Id != 0)
                {
                    dbContext.Entry(chapter).State = EntityState.Unchanged;
                }
            }
            else if (movedChapterIds.Contains(committedChapter.Id))
            {
                // Only moved source chapters had their MangaId/RelativePath/ModifiedAt committed;
                // map exactly those columns and leave any other pending edit on the chapter intact.
                chapter.Manga = callerPrimary;
                ApplyCleanProperty(dbContext, chapter, c => c.MangaId, callerPrimary.Id);
                ApplyCleanProperty(
                    dbContext,
                    chapter,
                    c => c.RelativePath,
                    committedChapter.RelativePath
                );
                ApplyCleanProperty(
                    dbContext,
                    chapter,
                    c => c.ModifiedAt,
                    committedChapter.ModifiedAt
                );
            }
            // A pre-existing primary chapter was not touched by the merge commit: leave its
            // properties, state and pending edits alone.

            committedChapters.Add(chapter);
        }

        var removedSourceIds = mergeOperations
            .Select(operation => operation.SourceManga.Id)
            .ToHashSet();
        foreach (int sourceId in removedSourceIds)
        {
            if (!callerMangas.TryGetValue(sourceId, out Manga? callerSource))
            {
                continue;
            }

            callerSource.Chapters.Clear();
            callerSource.OtherTitles.Clear();
            EntityEntry<Manga> sourceEntry = dbContext.Entry(callerSource);
            if (sourceEntry.State != EntityState.Detached)
            {
                sourceEntry.State = EntityState.Detached;
            }
        }

        var committedChapterIds = committedChapters.Select(chapter => chapter.Id).ToHashSet();
        List<Chapter> pendingAddedPrimaryChapters = callerPrimary
            .Chapters.Where(chapter =>
                !committedChapterIds.Contains(chapter.Id)
                && dbContext.Entry(chapter).State == EntityState.Added
            )
            .ToList();

        callerPrimary.Chapters.Clear();
        callerPrimary.Chapters.AddRange(committedChapters);
        foreach (Chapter pendingAdded in pendingAddedPrimaryChapters)
        {
            if (callerPrimary.Chapters.Contains(pendingAdded))
            {
                continue;
            }

            pendingAdded.Manga = callerPrimary;
            callerPrimary.Chapters.Add(pendingAdded);
        }

        // Collect every tracked or caller-collection title that belongs to the primary manga,
        // including pending Added rows whose MangaId may still be zero until fixup runs.
        var primaryTitleCandidates = new Dictionary<string, List<MangaAlternativeTitle>>(
            StringComparer.Ordinal
        );
        void AddPrimaryTitleCandidate(MangaAlternativeTitle candidate)
        {
            if (string.IsNullOrEmpty(candidate.Title))
            {
                return;
            }

            if (
                !primaryTitleCandidates.TryGetValue(
                    candidate.Title,
                    out List<MangaAlternativeTitle>? candidates
                )
            )
            {
                candidates = [];
                primaryTitleCandidates[candidate.Title] = candidates;
            }

            if (!candidates.Contains(candidate))
            {
                candidates.Add(candidate);
            }
        }

        foreach (
            EntityEntry<MangaAlternativeTitle> entry in dbContext
                .ChangeTracker.Entries<MangaAlternativeTitle>()
                .ToList()
        )
        {
            MangaAlternativeTitle title = entry.Entity;
            if (
                title.MangaId == callerPrimary.Id
                || (
                    entry.State == EntityState.Added
                    && (
                        ReferenceEquals(title.Manga, callerPrimary)
                        || callerPrimary.OtherTitles.Contains(title)
                    )
                )
            )
            {
                AddPrimaryTitleCandidate(title);
            }
            else if (removedSourceIds.Contains(title.MangaId))
            {
                entry.State = EntityState.Detached;
            }
        }

        foreach (MangaAlternativeTitle title in callerPrimary.OtherTitles)
        {
            if (
                title.MangaId == callerPrimary.Id
                || ReferenceEquals(title.Manga, callerPrimary)
                || dbContext.Entry(title).State == EntityState.Added
            )
            {
                AddPrimaryTitleCandidate(title);
            }
        }

        // Resolve duplicate-title candidates (for example a pending Added row whose key has not
        // been fixed up yet alongside an existing row): keep one instance and detach the extra
        // pending Added row so a later SaveChanges cannot collide on the composite key.
        var primaryTitles = new Dictionary<string, MangaAlternativeTitle>(StringComparer.Ordinal);
        foreach (var pair in primaryTitleCandidates)
        {
            MangaAlternativeTitle keeper = pair.Value[0];
            for (int i = 1; i < pair.Value.Count; i++)
            {
                MangaAlternativeTitle candidate = pair.Value[i];
                if (
                    dbContext.Entry(keeper).State == EntityState.Added
                    && dbContext.Entry(candidate).State != EntityState.Added
                )
                {
                    keeper = candidate;
                }
            }

            foreach (MangaAlternativeTitle candidate in pair.Value)
            {
                if (ReferenceEquals(candidate, keeper))
                {
                    continue;
                }

                EntityEntry<MangaAlternativeTitle> candidateEntry = dbContext.Entry(candidate);
                if (candidateEntry.State == EntityState.Added)
                {
                    candidateEntry.State = EntityState.Detached;
                }
            }

            primaryTitles[pair.Key] = keeper;
        }

        var committedTitles = new List<MangaAlternativeTitle>(commit.Titles.Count);
        foreach (
            MangaAlternativeTitle committedTitle in commit.Titles.OrderBy(
                title => title.Title,
                StringComparer.Ordinal
            )
        )
        {
            if (!primaryTitles.TryGetValue(committedTitle.Title, out MangaAlternativeTitle? title))
            {
                title = new MangaAlternativeTitle
                {
                    Title = committedTitle.Title,
                    Manga = callerPrimary,
                    MangaId = callerPrimary.Id,
                };
                if (commit.CreatedAtFromReadBack)
                {
                    title.CreatedAt = committedTitle.CreatedAt;
                }

                primaryTitles[title.Title] = title;
                dbContext.Entry(title).State = EntityState.Unchanged;
            }
            else
            {
                EntityEntry<MangaAlternativeTitle> entry = dbContext.Entry(title);
                title.Manga = callerPrimary;
                if (entry.State is EntityState.Added or EntityState.Detached)
                {
                    // A pending Added title matched a committed row (for example a title that was
                    // transferred from the source by this merge). Make it the committed row so the
                    // next SaveChanges neither reactivates its insert nor duplicates the key.
                    title.MangaId =
                        committedTitle.MangaId != 0 ? committedTitle.MangaId : callerPrimary.Id;
                    if (commit.CreatedAtFromReadBack)
                    {
                        title.CreatedAt = committedTitle.CreatedAt;
                    }

                    entry.State = EntityState.Unchanged;
                    foreach (PropertyEntry property in entry.Properties)
                    {
                        if (property.Metadata.IsKey())
                        {
                            continue;
                        }

                        property.OriginalValue = property.CurrentValue;
                        property.IsModified = false;
                    }
                }
                else
                {
                    // Existing tracked row: leave any unrelated pending edit (for example
                    // CreatedAt) intact.
                    title.Manga = callerPrimary;
                }
            }

            committedTitles.Add(title);
        }

        var committedTitleSet = committedTitles
            .Select(title => title.Title)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var pair in primaryTitles)
        {
            if (committedTitleSet.Contains(pair.Key))
            {
                continue;
            }

            EntityEntry<MangaAlternativeTitle> entry = dbContext.Entry(pair.Value);
            if (entry.State == EntityState.Added)
            {
                // A genuinely pending Added title that this merge did not commit stays pending so
                // a later caller SaveChanges inserts it.
                pair.Value.Manga = callerPrimary;
                if (pair.Value.MangaId == 0)
                {
                    pair.Value.MangaId = callerPrimary.Id;
                }

                committedTitles.Add(pair.Value);
                continue;
            }

            if (entry.State != EntityState.Detached)
            {
                entry.State = EntityState.Detached;
            }
        }

        callerPrimary.OtherTitles.Clear();
        callerPrimary.OtherTitles.AddRange(committedTitles);

        foreach (MergeOperation operation in mergeOperations)
        {
            foreach (ChapterMoveOperation move in operation.ChapterMoves)
            {
                if (callerChapters.TryGetValue(move.Chapter.Id, out Chapter? callerChapter))
                {
                    move.Chapter = callerChapter;
                }
            }
        }
    }

    /// <summary>
    ///     Updates one property to a committed value and leaves it clean (current = original, not
    ///     modified), without touching any other property's pending edit or the entity's state.
    /// </summary>
    private static void ApplyCleanProperty<TEntity, TProperty>(
        ApplicationDbContext context,
        TEntity entity,
        Expression<Func<TEntity, TProperty>> propertyExpression,
        TProperty value
    )
        where TEntity : class
    {
        EntityEntry<TEntity> entry = context.Entry(entity);
        if (entry.State == EntityState.Detached)
        {
            entry.State = EntityState.Unchanged;
        }

        PropertyEntry<TEntity, TProperty> property = entry.Property(propertyExpression);
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }

    private sealed record LibraryRootEvaluation(bool Succeeded, bool Aliased, string? Reason);

    private sealed record CrossLibraryRootEvaluation(
        bool Succeeded,
        string? SourceRoot,
        string? TargetRoot,
        string? Reason
    );

    private enum MergePlanningRefusalKind
    {
        TargetRootAliased,
        TargetRootUnavailable,
        SourceRootAliased,
        SourceRootUnavailable,
        SourceCrossLibraryRootsAliased,
    }

    private sealed record MergePlanningRefusal(
        MergePlanningRefusalKind Kind,
        int MangaId,
        string? MangaTitle,
        int LibraryId,
        int OtherLibraryId,
        string? Root,
        string? OtherRoot,
        string? Reason
    );

    private sealed record MergePreflightPlan(
        List<SourceMergePlan> SourcePlans,
        Library? PrimaryLibrary,
        MergePlanningRefusal? PrimaryRootFailure,
        Manga Primary
    );

    private enum ChapterPreSkipKind
    {
        None,
        SourcePathUnresolved,
        SourceMissing,
    }

    private sealed class SourceMergePlan
    {
        public required Manga Manga { get; init; }
        public bool SkipManga { get; set; }
        public bool NoLibrary { get; set; }
        public MergePlanningRefusal? Failure { get; set; }
        public OriginalArchiveIndex? SourceOriginals { get; set; }
        public List<SourceChapterPlan> Chapters { get; } = [];
    }

    private sealed class SourceChapterPlan
    {
        public required Chapter Chapter { get; init; }
        public ChapterPreSkipKind PreSkip { get; set; }
        public string? SourcePath { get; set; }
        public string? SourcePathError { get; set; }
        public string? TargetPath { get; set; }
        public string? TargetPathError { get; set; }
        public bool TargetExists { get; set; }
        public ArchiveDecision? SourceDecision { get; set; }
        public ArchiveDecision? TargetPrimaryDecision { get; set; }
        public ArchiveDecision? TargetSourceDecision { get; set; }
    }

    private class MergeOperation
    {
        public required Manga SourceManga { get; set; }
        public required List<ChapterMoveOperation> ChapterMoves { get; set; }
        public required List<string> TitlesToTransfer { get; set; }
        public required OriginalArchiveIndex SourceOriginals { get; set; }
        public required OriginalArchiveIndex TargetOriginals { get; set; }
        public required List<OriginalArchiveEntry> SourceEntries { get; init; }
        public required List<OriginalArchiveEntry> TargetEntries { get; init; }
        public required string? SourceNotUpscaledRoot { get; init; }
    }

    private class ChapterMoveOperation
    {
        public required Chapter Chapter { get; set; }
        public required string SourcePath { get; set; }
        public required string TargetPath { get; set; }
        public required string? UpscaledSourcePath { get; set; }
        public required ExtractedMetadata ExistingMetadata { get; set; }
        public required string NewRelativePath { get; set; }
    }
}
