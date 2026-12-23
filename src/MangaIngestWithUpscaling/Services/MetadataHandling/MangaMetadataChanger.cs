using System.Data;
using System.Xml;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

[RegisterScoped]
public class MangaMetadataChanger(
    IMetadataHandlingService metadataHandling,
    ApplicationDbContext dbContext,
    IDialogService dialogService,
    ILogger<MangaMetadataChanger> logger,
    ITaskQueue taskQueue,
    IFileSystem fileSystem,
    IChapterChangedNotifier chapterChangedNotifier,
    IStringLocalizer<MangaMetadataChanger> loc,
    IChapterMergePostCommitRecoveryService? postCommitRecoveryService = null,
    IDbContextFactory<ApplicationDbContext>? dbContextFactory = null
) : IMangaMetadataChanger
{
    /// <summary>
    ///     Creates a short-lived context for one read or write, never falling back to the injected
    ///     circuit-scoped <see cref="ApplicationDbContext" />. Refuses fail-closed when no factory is
    ///     available and the scoped context's options cannot build a fresh context.
    /// </summary>
    private ApplicationDbContext CreateFreshDbContext() =>
        dbContextFactory?.CreateDbContext()
        ?? ChapterMergePendingRecovery.TryCreateFreshDbContext(dbContext)
        ?? throw new InvalidOperationException(
            "A fresh ApplicationDbContext could not be created for this metadata mutation; refusing fail-closed instead of using the shared context."
        );

    /// <summary>
    ///     Test-only observer invoked with the new protected-original snapshot after each successful
    ///     per-chapter delta update, so tests can assert the working snapshot is updated in constant
    ///     work rather than rebuilt from the full entry set.
    /// </summary>
    internal Action<OriginalArchiveIndex>? OnProtectedOriginalsSnapshotChanged { get; set; }

    /// <summary>
    ///     Test-only seam invoked with the current protected-original snapshot immediately before a
    ///     per-chapter delta is applied, so tests can invalidate it to exercise the fail-closed path.
    /// </summary>
    internal Action<OriginalArchiveIndex?>? BeforeApplyingProtectedOriginalDeltaForTests { get; set; }

    /// <inheritdoc/>
    public async Task ApplyMangaTitleToUpscaledAsync(
        Chapter chapter,
        string newTitle,
        string origChapterPath,
        OriginalArchiveIndex? protectedOriginals = null,
        LibraryMutationBatch? heldLibraryBatch = null
    )
    {
        if (chapter.Manga == null || chapter.Manga.Library == null)
        {
            throw new ArgumentNullException(loc["Error_MangaOrLibraryNotFound"]);
        }

        Library callerLibrary = chapter.Manga.Library;
        int expectedMangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga.Id;
        string expectedRelativePath = chapter.RelativePath;
        string expectedFileName = chapter.FileName;
        bool expectedIsUpscaled = chapter.IsUpscaled;
        int? expectedUpscalerProfileId = chapter.UpscalerProfileId;

        // Reuse a caller-validated snapshot when supplied; otherwise load one only through the
        // shared-read-lease preflight over fresh contexts. The fresh library is resolved either way
        // (the snapshot only protects originals), because a stale caller library must not determine
        // the roots, expected values or target path. Whatever snapshot ends up here is re-validated
        // under the gate held for the move, so a stale or incomplete reuse target fails closed to a
        // fresh load rather than mutating against it.
        bool suppliedProtectedOriginals = protectedOriginals is not null;
        Library currentLibrary = await ResolveFreshApplyCurrentLibraryAsync(
            chapter,
            callerLibrary,
            CancellationToken.None
        );
        UscaledSourceLibrary? resolvedSourceLibrary = null;

        // Resolve fresh roots and derive the target before the original-archive preflight so a
        // stale caller root (empty or aliased) is not used to refuse before the fresh row is
        // consulted, while an unresolvable fresh row still fails on the caller's own root/file
        // checks rather than only later. The plan is re-derived after the preflight in case the
        // fresh library changed while the index was loading.
        ApplyPathPlan plan = await DeriveApplyPathPlanAsync(
            currentLibrary,
            chapter,
            newTitle,
            origChapterPath,
            CancellationToken.None
        );

        if (!suppliedProtectedOriginals)
        {
            ApplyOriginalsPreflight preflight = await PreflightApplyOriginalsAsync(
                chapter,
                origChapterPath,
                CancellationToken.None
            );
            if (preflight.Index is null || preflight.CurrentLibrary is null)
            {
                string reason = preflight.RefusalReason
                    ?? "no complete fresh versioned original archive index is available under the library mutation gate for applying the manga title";
                string message =
                    $"Refusing to apply manga title '{newTitle}' to upscaled chapter {chapter.Id}: {reason}. No files or metadata were changed.";
                logger.LogError(message);
                throw new InvalidOperationException(message);
            }

            protectedOriginals = preflight.Index;
            currentLibrary = preflight.CurrentLibrary;
            resolvedSourceLibrary = preflight.SourceLibrary;
            plan = await DeriveApplyPathPlanAsync(
                currentLibrary,
                chapter,
                newTitle,
                origChapterPath,
                CancellationToken.None
            );
        }

        string upscaledLibraryPath = plan.UpscaledLibraryPath;
        string newChapterPath = plan.NewChapterPath;
        string targetRelativePath = plan.TargetRelativePath;

        // A library move or merge can enqueue this relocation with the upscaled archive still at
        // its old library's upscaled path. Locate that configured library's root and protect both
        // libraries' originals; an incomplete combined index refuses without moving anything.
        bool sourcePathOutsideCurrentRoot = !ArchiveFileSafety.IsStrictlyUnderDirectory(
            origChapterPath,
            upscaledLibraryPath
        );
        if (suppliedProtectedOriginals && sourcePathOutsideCurrentRoot)
        {
            UscaledSourceLibrary? sourceLibrary;
            await using (ApplicationDbContext sourceQueryContext = CreateFreshDbContext())
            {
                sourceLibrary = await TryResolveUpscaledSourceLibraryAsync(
                    sourceQueryContext,
                    currentLibrary,
                    origChapterPath,
                    CancellationToken.None
                );
            }

            if (sourceLibrary is not null)
            {
                resolvedSourceLibrary = sourceLibrary;
                // When the snapshot in use already covers the source library's configured roots it
                // already carries the source originals (e.g. a combined index the caller validated in
                // pre-flight); reuse it verbatim instead of reloading and recombining. The move
                // helper re-validates under its held gate, so a stale reuse still falls back to a
                // fresh load.
                LibraryRootSet sourceRoots = LibraryRootSet.Create(
                    LibraryMutationValidation.ConfiguredRoots(sourceLibrary.Library)
                );
                bool reusedCoversSource =
                    suppliedProtectedOriginals
                    && protectedOriginals!.IsComplete
                    && protectedOriginals.MutationStamp.Covers(sourceRoots);
                if (!reusedCoversSource)
                {
                    OriginalArchiveIndex sourceLibraryOriginals;
                    await using (ApplicationDbContext sourceLoadContext = CreateFreshDbContext())
                    {
                        sourceLibraryOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
                            sourceLoadContext,
                            sourceLibrary.Library,
                            CancellationToken.None
                        );
                    }

                    string?[] combinedRoots = LibraryMutationValidation
                        .ConfiguredRoots(currentLibrary)
                        .Concat(LibraryMutationValidation.ConfiguredRoots(sourceLibrary.Library))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    OriginalArchiveIndex combinedOriginals = OriginalArchiveIndex.Combine(
                        protectedOriginals!,
                        sourceLibraryOriginals,
                        combinedRoots
                    );
                    if (
                        !protectedOriginals!.IsComplete
                        || !sourceLibraryOriginals.IsComplete
                        || !combinedOriginals.IsComplete
                    )
                    {
                        string reason =
                            $"Refusing to relocate upscaled chapter {chapter.Id} from source library {sourceLibrary.Library.Id} ({sourceLibrary.Root}) to title '{newTitle}' because the original archive index for the relocation is incomplete (current: {protectedOriginals.FailureReason ?? "complete"}, source: {sourceLibraryOriginals.FailureReason ?? "complete"}, combined: {combinedOriginals.FailureReason ?? "complete"}). No files were changed.";
                        logger.LogError(reason);
                        throw new InvalidOperationException(reason);
                    }

                    protectedOriginals = combinedOriginals;
                }
            }
            // When no configured library owns the source path, keep the current root so the move
            // helper refuses containment and preserves every file.
        }

        string sourceLibraryRoot = resolvedSourceLibrary?.Root ?? upscaledLibraryPath;

        // Keep the helper and caller graph on the same resolved current roots. Only sync roots onto
        // the tracked library when it is the same library row; when the caller's manga still points
        // at a different (old) library after a concurrent move, leave that old library untouched and
        // rebind the navigation to the resolved current library so the later graph is consistent.
        Library? trackedCurrentLibrary = chapter.Manga?.Library;
        if (trackedCurrentLibrary is not null)
        {
            Manga callerManga = chapter.Manga!;
            // Guard pending caller library assignments in every branch before any Entry call can
            // trigger DetectChanges: relationship fixup would rewrite the navigation to the pending
            // library (or null when that target is untracked) before the move helper reads its roots.
            EnsureCallerLibraryAssignmentHasNoConflictingPendingEdit(
                callerManga,
                trackedCurrentLibrary,
                currentLibrary
            );

            if (trackedCurrentLibrary.Id == currentLibrary.Id)
            {
                if (!ReferenceEquals(trackedCurrentLibrary, currentLibrary))
                {
                    EnsureTrackedLibraryRootsHaveNoConflictingPendingEdits(
                        trackedCurrentLibrary,
                        currentLibrary
                    );
                    SyncTrackedLibraryRootsFromFresh(trackedCurrentLibrary, currentLibrary);
                }
            }
            else
            {
                Library? trackedResolvedLibrary = dbContext.Libraries.Local.FirstOrDefault(
                    library => library.Id == currentLibrary.Id
                );
                if (trackedResolvedLibrary is null)
                {
                    trackedResolvedLibrary = currentLibrary;
                    var resolvedEntry = dbContext.Entry(trackedResolvedLibrary);
                    if (resolvedEntry.State == EntityState.Detached)
                    {
                        // Track only the library row; the detached fresh row may still carry a
                        // relationship graph from the preflight query that conflicts with the
                        // caller's already-tracked manga/chapter instances.
                        resolvedEntry.State = EntityState.Unchanged;
                    }
                }
                else
                {
                    // A resolved library already tracked locally may be stale or carry pending root
                    // edits. Sync its roots from the fresh row when there is no conflicting pending
                    // edit so the move helper (which reads roots from chapter.Manga.Library) and the
                    // applied path plan agree; fail closed rather than discard pending root edits.
                    EnsureTrackedLibraryRootsHaveNoConflictingPendingEdits(
                        trackedResolvedLibrary,
                        currentLibrary
                    );
                    SyncTrackedLibraryRootsFromFresh(trackedResolvedLibrary, currentLibrary);
                }

                callerManga.Library = trackedResolvedLibrary;
                var mangaEntry = dbContext.Entry(callerManga);
                if (mangaEntry.State == EntityState.Detached)
                {
                    callerManga.LibraryId = currentLibrary.Id;
                }
                else if (mangaEntry.State is not (EntityState.Added or EntityState.Deleted))
                {
                    var libraryIdProperty = mangaEntry.Property(nameof(Manga.LibraryId));
                    callerManga.LibraryId = currentLibrary.Id;
                    libraryIdProperty.OriginalValue = currentLibrary.Id;
                    libraryIdProperty.CurrentValue = currentLibrary.Id;
                    libraryIdProperty.IsModified = false;
                    if (
                        mangaEntry.State == EntityState.Modified
                        && !mangaEntry.Properties.Any(property => property.IsModified)
                    )
                    {
                        mangaEntry.State = EntityState.Unchanged;
                    }
                }
            }
        }

        IReadOnlyCollection<string> ownedSeriesTitles = await LoadOwnedSeriesTitlesFreshAsync(
            chapter.Manga,
            chapter.MangaId,
            logger,
            CancellationToken.None,
            newTitle
        );

        string[] expectedCurrentRoots = BuildLibraryRoots(currentLibrary);
        UscaledSourceLibrary? expectedSourceLibrary = resolvedSourceLibrary;
        FreshOriginalArchiveIndexLoader freshOriginalLoader = token =>
            LoadFreshCombinedOriginalsAsync(currentLibrary, resolvedSourceLibrary, token);

        UpscaledFileReconciliationResult moveResult =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                logger,
                chapter,
                origChapterPath,
                newChapterPath,
                newTitle,
                CancellationToken.None,
                ownedSeriesTitles,
                protectedOriginals,
                sourceLibraryRootOverride: sourceLibraryRoot,
                heldLibraryBatch: heldLibraryBatch,
                freshOriginalsLoader: freshOriginalLoader,
                validateUnderHeldGateAsync: token =>
                    ValidateApplyUnderHeldGateAsync(
                        chapter,
                        expectedMangaId,
                        expectedRelativePath,
                        expectedFileName,
                        expectedIsUpscaled,
                        expectedUpscalerProfileId,
                        currentLibrary.Id,
                        expectedCurrentRoots,
                        expectedSourceLibrary,
                        origChapterPath,
                        token
                    )
            );
        // Only a satisfied result whose final path is the verified expected target may move the row.
        // A refusal/recovery outcome preserves both files and leaves the row on its verified source.
        bool handled =
            moveResult.IsSatisfied
            && !string.IsNullOrWhiteSpace(moveResult.FinalPath)
            && ArchiveFileSafety.PathsAreExactlyEqual(moveResult.FinalPath, newChapterPath);

        bool targetExistsAfter =
            fileSystem.FileExists(newChapterPath) || File.Exists(newChapterPath);
        if (!handled && !targetExistsAfter)
        {
            if (moveResult.Reason is not null)
            {
                logger.LogWarning(
                    "Could not reconcile upscaled chapter {ChapterId} from {SourcePath} to {TargetPath}: {Reason}",
                    chapter.Id,
                    origChapterPath,
                    newChapterPath,
                    moveResult.Reason
                );
            }

            string notFoundMessage = loc["Error_ChapterFileNotFound"];
            if (!string.IsNullOrWhiteSpace(moveResult.Reason))
            {
                notFoundMessage = $"{notFoundMessage}: {moveResult.Reason}";
            }

            throw new InvalidOperationException(notFoundMessage);
        }

        bool needsIntegrityRecovery = !handled && (moveResult.RecoveryNeeded || targetExistsAfter);

        bool pathChanged =
            handled
            && !string.Equals(chapter.RelativePath, targetRelativePath, StringComparison.Ordinal);
        if (pathChanged)
        {
            string previousRelativePath = chapter.RelativePath;
            string[] graphRoots = resolvedSourceLibrary is null
                ? BuildLibraryRoots(currentLibrary)
                : BuildLibraryRoots(currentLibrary)
                    .Concat(BuildLibraryRoots(resolvedSourceLibrary.Library))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            try
            {
                DateTime committedModifiedAt;
                if (heldLibraryBatch is null)
                {
                    await using LibraryMutationBatch ownedBatch =
                        await LibraryArchiveMutationGate.AcquireBatchAsync(
                            graphRoots,
                            CancellationToken.None
                        );
                    committedModifiedAt = await PersistAppliedChapterRelativePathAsync(
                        chapter,
                        expectedMangaId,
                        previousRelativePath,
                        expectedFileName,
                        expectedIsUpscaled,
                        expectedUpscalerProfileId,
                        targetRelativePath,
                        graphRoots,
                        ownedBatch,
                        publishMutationVersion: true,
                        CancellationToken.None
                    );
                }
                else
                {
                    // The caller owns the gate and publication: a fresh batch here would deadlock
                    // against the held one. The save commits under that gate; marking the batch after
                    // the save (like the non-held overload's explicit publish) makes the caller's
                    // single publication cover the row update while a failed save publishes nothing.
                    committedModifiedAt = await PersistAppliedChapterRelativePathAsync(
                        chapter,
                        expectedMangaId,
                        previousRelativePath,
                        expectedFileName,
                        expectedIsUpscaled,
                        expectedUpscalerProfileId,
                        targetRelativePath,
                        graphRoots,
                        heldLibraryBatch,
                        publishMutationVersion: false,
                        CancellationToken.None
                    );
                    heldLibraryBatch.MarkMutationStarting();
                }

                chapter.RelativePath = targetRelativePath;
                chapter.ModifiedAt = committedModifiedAt;
                MarkTrackedPropertiesClean(
                    chapter,
                    nameof(Chapter.RelativePath),
                    nameof(Chapter.ModifiedAt)
                );
            }
            catch (Exception ex)
            {
                chapter.RelativePath = previousRelativePath;
                logger.LogError(
                    ex,
                    "Failed to persist the upscaled chapter {ChapterId} relative path after reconciling its archive; scheduling integrity recovery.",
                    chapter.Id
                );
                await TryEnqueueIntegrityRecoveryAsync(chapter.Manga!.Library);
                throw;
            }
        }

        if (needsIntegrityRecovery)
        {
            // The helper preserved the files because either their identity/conflict could not be
            // verified or a source-missing target could not be confirmed as this chapter's archive.
            // The row stays on the verified source path (never rebound to an unverified target) and
            // integrity recovery is scheduled to reconcile the preserved files.
            logger.LogWarning(
                "Could not reconcile upscaled chapter conflict between source {SourcePath} and existing target {TargetPath}; leaving both files for integrity recovery.",
                origChapterPath,
                newChapterPath
            );
            await TryEnqueueIntegrityRecoveryAsync(chapter.Manga!.Library);
        }

        if (handled || pathChanged)
        {
            _ = chapterChangedNotifier.Notify(chapter, true);
        }
    }

    /// <inheritdoc/>
    public async Task<RenameResult?> ResolveTitleCollisionAsync(
        int mangaId,
        string newTitle,
        CancellationToken cancellationToken = default
    )
    {
        Manga? possibleCurrent;
        await using (ApplicationDbContext duplicateQueryContext = CreateFreshDbContext())
        {
            possibleCurrent = await duplicateQueryContext.MangaSeries.FirstOrDefaultAsync(
                m =>
                    m.Id != mangaId
                    && // prevent accidental self-merge
                    (m.PrimaryTitle == newTitle || m.OtherTitles.Any(t => t.Title == newTitle)),
                cancellationToken: cancellationToken
            );
        }

        if (possibleCurrent == null)
        {
            return null;
        }

        bool? consentToMerge = await dialogService.ShowMessageBoxAsync(
            loc["Dialog_MergeManga_Title"],
            loc["Dialog_MergeManga_Content"],
            yesText: loc["Dialog_MergeManga_Merge"],
            cancelText: loc["Dialog_MergeManga_Cancel"]
        );
        if (consentToMerge == true)
        {
            await taskQueue.EnqueueAsync(
                new MergeMangaTask(possibleCurrent, [new Manga { Id = mangaId }])
            );
            return RenameResult.Merged;
        }

        return RenameResult.Cancelled;
    }

    /// <inheritdoc/>
    public async Task<RenameResult> ChangeMangaTitle(
        Manga manga,
        string newTitle,
        bool addOldToAlternative = true,
        CancellationToken cancellationToken = default,
        IProgress<MangaRenameProgress>? progress = null
    )
    {
        // Revalidate the collision state after the caller's preflight prompt: another manga may
        // have claimed the title while the user was deciding. This method runs under the caller's
        // circuit gate, so it refuses instead of prompting for a merge here.
        Manga? possibleCurrent;
        await using (ApplicationDbContext duplicateQueryContext = CreateFreshDbContext())
        {
            possibleCurrent = await duplicateQueryContext.MangaSeries.FirstOrDefaultAsync(
                m =>
                    m.Id != manga.Id
                    && // prevent accidental self-merge
                    (m.PrimaryTitle == newTitle || m.OtherTitles.Any(t => t.Title == newTitle)),
                cancellationToken: cancellationToken
            );
        }

        if (possibleCurrent != null)
        {
            logger.LogWarning(
                "Refusing to rename manga {MangaId} ({PrimaryTitle}) to '{NewTitle}' because another manga ({ExistingMangaId}) now uses that title after the collision preflight. No database or file changes were made.",
                manga.Id,
                manga.PrimaryTitle,
                newTitle,
                possibleCurrent.Id
            );
            return RenameResult.Cancelled;
        }

        // Refresh the manga's library and chapter navigation from fresh rows before resolving
        // roots: a stale tracked Library after a concurrent library move would resolve files from
        // the old root, and the fresh read never queries the circuit-scoped context.
        await RefreshMangaAndLibraryAsync(manga, cancellationToken);

        if (manga.Library == null)
        {
            logger.LogError(loc["Error_MangaMustHaveLibrary"], manga.Id, manga.PrimaryTitle);
            return RenameResult.Cancelled;
        }

        var totalChapters = manga.Chapters.Count;
        progress?.Report(new MangaRenameProgress(totalChapters, 0, RenamePhase.Preparing, null));

        ArchiveDecision rootDecision = string.IsNullOrWhiteSpace(manga.Library.UpscaledLibraryPath)
            ? new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                "the library has no upscaled root configured"
            )
            : await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                manga.Library.NotUpscaledLibraryPath,
                manga.Library.UpscaledLibraryPath,
                logger,
                cancellationToken
            );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to rename manga {MangaId} ({PrimaryTitle}) because {Reason}. No database or file changes were made.",
                manga.Id,
                manga.PrimaryTitle,
                rootDecision.Reason
            );
            return RenameResult.Cancelled;
        }

        if (
            !await TryRecoverPendingMergeJournalsAsync(
                manga.Library,
                $"rename manga {manga.Id}",
                cancellationToken,
                manga.Chapters,
                [manga.PrimaryTitle, newTitle]
            )
        )
        {
            return RenameResult.Cancelled;
        }

        string[] renameLibraryRoots = BuildLibraryRoots(manga.Library);
        if (renameLibraryRoots.Length == 0)
        {
            logger.LogError(
                "Refusing to rename manga {MangaId} ({PrimaryTitle}) because the library has no configured root to synchronise library mutations for. No database or file changes were made.",
                manga.Id,
                manga.PrimaryTitle
            );
            return RenameResult.Cancelled;
        }

        // Wait for the library mutation gate and load the versioned original archive index once
        // under it. Loading only under the held gate avoids a duplicate full index scan before the
        // session and guarantees the snapshot used for pre-flight and deltas was loaded for this
        // mutation epoch.
        progress?.Report(
            new MangaRenameProgress(totalChapters, 0, RenamePhase.WaitingForGate, null)
        );
        LibraryMutationSession? acquiredRenameSession =
            await LibraryMutationSession.TryAcquireAsync(
                renameLibraryRoots,
                snapshot: null,
                freshOriginalsLoader: token =>
                    LoadFreshOriginalArchiveIndexAsync(manga.Library, token),
                logger,
                cancellationToken
            );
        if (acquiredRenameSession is null)
        {
            logger.LogError(
                "Refusing to rename manga {MangaId} ({PrimaryTitle}) because a fresh versioned original archive index could not be validated under the library mutation gate. No database or file changes were made.",
                manga.Id,
                manga.PrimaryTitle
            );
            return RenameResult.Cancelled;
        }

        await using LibraryMutationSession renameSession = acquiredRenameSession;
        LibraryMutationBatch renameBatch = renameSession.Batch;

        // Reload the manga/chapter rows under the held library gate. A rename that waited on the
        // gate while a merge/revert committed must pre-flight the fresh stored rows/paths, never
        // stale tracked instances that could move consumed parts or miss the merged target.
        List<Chapter>? freshChapters = await LoadFreshChaptersForRenameAsync(
            manga,
            cancellationToken
        );
        if (freshChapters is null)
        {
            logger.LogError(
                "Refusing to rename manga {MangaId} ({PrimaryTitle}) because its fresh database rows could not be loaded under the library mutation gate. No database or file changes were made.",
                manga.Id,
                manga.PrimaryTitle
            );
            return RenameResult.Cancelled;
        }

        string[] refreshedRoots = BuildLibraryRoots(manga.Library);
        if (!refreshedRoots.SequenceEqual(renameLibraryRoots, StringComparer.Ordinal))
        {
            logger.LogError(
                "Refusing to rename manga {MangaId} ({PrimaryTitle}) because its library roots changed while waiting for the library mutation gate. No database or file changes were made.",
                manga.Id,
                manga.PrimaryTitle
            );
            return RenameResult.Cancelled;
        }

        // The working protected-original snapshot starts at the index loaded under the gate and is
        // updated only by cheap per-chapter deltas for verified moves. A failed or ambiguous
        // mutation invalidates the snapshot, which aborts all further mutations fail-closed instead
        // of rebuilding the index from mutable bookkeeping.
        OriginalArchiveIndex? protectedOriginals = renameSession.Index;
        bool protectedOriginalsLost = false;

        // Step 1: Pre-flight validation - check if all files can be processed and collect operation plan
        var renameOperations = new List<ChapterRenameOperation>();
        var canRenameAllChapters = true;
        var requiresIntegrityRecovery = false;
        string notUpscaledLibraryRoot = manga.Library.NotUpscaledLibraryPath;

        totalChapters = freshChapters.Count;
        var checkedChapters = 0;
        progress?.Report(new MangaRenameProgress(totalChapters, 0, RenamePhase.Checking, null));

        foreach (var chapter in freshChapters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                protectedOriginals is null
                || protectedOriginals.IsStale
                || !protectedOriginals.IsChapterPathLookupUsable
            )
            {
                logger.LogError(
                    "Refusing to rename manga {MangaId} ({PrimaryTitle}) because the protected original archive snapshot is no longer usable. No database or file changes were made.",
                    manga.Id,
                    manga.PrimaryTitle
                );
                protectedOriginals = null;
                canRenameAllChapters = false;
                break;
            }

            checkedChapters++;
            progress?.Report(
                new MangaRenameProgress(
                    totalChapters,
                    checkedChapters,
                    RenamePhase.Checking,
                    chapter.FileName
                )
            );

            if (
                !ChapterArchivePath.TryResolveForMutation(
                    notUpscaledLibraryRoot,
                    chapter.RelativePath,
                    out _,
                    out string currentPathError
                )
            )
            {
                logger.LogError(
                    "Refusing to rename chapter {FileName}: {Error}. No database or file changes were made.",
                    chapter.FileName,
                    currentPathError
                );
                canRenameAllChapters = false;
                continue;
            }

            var currentChapterPath = Path.Combine(
                manga.Library.NotUpscaledLibraryPath,
                chapter.RelativePath
            );
            if (!fileSystem.FileExists(currentChapterPath))
            {
                logger.LogWarning(
                    "Chapter file not found: {ChapterPath}. Skipping chapter.",
                    currentChapterPath
                );
                requiresIntegrityRecovery = true;
                continue;
            }

            // Moving a chapter's own original is only allowed when it matches that chapter's
            // recorded original identity and is distinct from every other chapter's originals.
            ArchiveDecision ownOriginalDecision = protectedOriginals.Evaluate(
                currentChapterPath,
                chapter.Id,
                operationTargetsOwnOriginal: true,
                logger
            );
            if (ownOriginalDecision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to rename chapter {FileName} at {SourcePath}: {Reason}. No database or file changes were made.",
                    chapter.FileName,
                    currentChapterPath,
                    ownOriginalDecision.Reason
                );
                canRenameAllChapters = false;
                continue;
            }

            string newRelativePath = ChapterArchivePath.Relative(newTitle, chapter.FileName);
            if (
                !ChapterArchivePath.TryResolveForMutation(
                    notUpscaledLibraryRoot,
                    newRelativePath,
                    out _,
                    out string newRelativeError
                )
            )
            {
                logger.LogError(
                    "Refusing to rename chapter {FileName} to '{NewRelativePath}': {Error}. No database or file changes were made.",
                    chapter.FileName,
                    newRelativePath,
                    newRelativeError
                );
                canRenameAllChapters = false;
                continue;
            }

            var newChapterPath = Path.Combine(
                manga.Library.NotUpscaledLibraryPath,
                newRelativePath
            );

            ArchiveDecision newTargetDecision = protectedOriginals.Evaluate(
                newChapterPath,
                chapter.Id,
                operationTargetsOwnOriginal: false,
                logger
            );
            // A target that is merely another spelling of this chapter's own original (for example
            // a symlinked series directory) is not a protected conflict with another chapter; the
            // post-commit reconciliation preserves both spellings and schedules recovery.
            bool newTargetIsOwnOriginalAlias = false;
            if (
                newTargetDecision.Action != ArchiveMutationDecision.Proceed
                && protectedOriginals.IsComplete
                && !protectedOriginals.IsStale
            )
            {
                ArchiveDecision ownAliasDecision = protectedOriginals.Evaluate(
                    newChapterPath,
                    chapter.Id,
                    operationTargetsOwnOriginal: true,
                    NullLogger.Instance
                );
                newTargetIsOwnOriginalAlias =
                    ownAliasDecision.Action == ArchiveMutationDecision.Proceed;
            }

            if (
                newTargetDecision.Action != ArchiveMutationDecision.Proceed
                && !newTargetIsOwnOriginalAlias
            )
            {
                logger.LogError(
                    "Refusing to rename chapter {FileName} to {TargetPath}: {Reason}. No database or file changes were made.",
                    chapter.FileName,
                    newChapterPath,
                    newTargetDecision.Reason
                );
                canRenameAllChapters = false;
                continue;
            }

            if (fileSystem.FileExists(newChapterPath))
            {
                logger.LogWarning(
                    "Chapter file already exists at target path: {TargetPath}. Cannot rename manga.",
                    newChapterPath
                );
                canRenameAllChapters = false;
                continue;
            }

            // Check if we can read existing metadata
            ExtractedMetadata? existingMetadata = null;
            try
            {
                existingMetadata = await metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
                    currentChapterPath
                );
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to read metadata from {ChapterPath}. Skipping chapter.",
                    currentChapterPath
                );
                requiresIntegrityRecovery = true;
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();

            string? currentUpscaledPath = null;
            string? newUpscaledPath = null;
            if (!string.IsNullOrEmpty(manga.Library.UpscaledLibraryPath))
            {
                string upscaledRoot = manga.Library.UpscaledLibraryPath;
                currentUpscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
                if (fileSystem.FileExists(currentUpscaledPath))
                {
                    // An upscaled path that resolves to any recorded original (for example an
                    // internal symlink pointing at another chapter's original) must never be moved,
                    // deleted or have its metadata rewritten.
                    ArchiveDecision upscaledSourceDecision = protectedOriginals.Evaluate(
                        currentUpscaledPath,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        logger
                    );
                    if (
                        upscaledSourceDecision.Action != ArchiveMutationDecision.Proceed
                        || !ChapterArchivePath.TryResolveForMutation(
                            upscaledRoot,
                            chapter.RelativePath,
                            out _,
                            out _
                        )
                    )
                    {
                        logger.LogError(
                            "Refusing to rename upscaled chapter {FileName} at {SourcePath}: {Reason}. No database or file changes were made.",
                            chapter.FileName,
                            currentUpscaledPath,
                            upscaledSourceDecision.Action != ArchiveMutationDecision.Proceed
                                ? upscaledSourceDecision.Reason
                                : "the stored upscaled path is not strictly inside the upscaled library root"
                        );
                        canRenameAllChapters = false;
                        continue;
                    }

                    string newUpscaledRelative = ChapterArchivePath.Relative(
                        newTitle,
                        chapter.FileName
                    );
                    newUpscaledPath = Path.Combine(upscaledRoot, newUpscaledRelative);
                    ArchiveDecision upscaledTargetDecision = protectedOriginals.Evaluate(
                        newUpscaledPath,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        logger
                    );
                    if (
                        upscaledTargetDecision.Action != ArchiveMutationDecision.Proceed
                        || !ChapterArchivePath.TryResolveForMutation(
                            upscaledRoot,
                            newUpscaledRelative,
                            out _,
                            out _
                        )
                    )
                    {
                        logger.LogError(
                            "Refusing to rename upscaled chapter {FileName} to {TargetPath}: {Reason}. No database or file changes were made.",
                            chapter.FileName,
                            newUpscaledPath,
                            upscaledTargetDecision.Action != ArchiveMutationDecision.Proceed
                                ? upscaledTargetDecision.Reason
                                : "the target upscaled path is not strictly inside the upscaled library root"
                        );
                        canRenameAllChapters = false;
                        continue;
                    }

                    if (fileSystem.FileExists(newUpscaledPath))
                    {
                        logger.LogWarning(
                            "Upscaled chapter file already exists at target path: {TargetPath}. Cannot rename manga.",
                            newUpscaledPath
                        );
                        canRenameAllChapters = false;
                        continue;
                    }
                }
                else
                {
                    currentUpscaledPath = null; // File doesn't exist, skip upscaled operations
                }
            }

            renameOperations.Add(
                new ChapterRenameOperation
                {
                    Chapter = chapter,
                    CurrentPath = currentChapterPath,
                    NewPath = newChapterPath,
                    CurrentUpscaledPath = currentUpscaledPath,
                    NewUpscaledPath = newUpscaledPath,
                    ExistingMetadata = existingMetadata,
                    CurrentRelativePath = Path.GetRelativePath(
                        manga.Library.NotUpscaledLibraryPath,
                        currentChapterPath
                    ),
                    NewRelativePath = Path.GetRelativePath(
                        manga.Library.NotUpscaledLibraryPath,
                        newChapterPath
                    ),
                }
            );
        }

        if (!canRenameAllChapters)
        {
            logger.LogError(
                "Cannot rename manga {MangaId} ({PrimaryTitle}) due to conflicting target files. Aborting rename.",
                manga.Id,
                manga.PrimaryTitle
            );
            return RenameResult.Cancelled;
        }

        if (renameOperations.Count == 0)
        {
            logger.LogWarning(
                "No chapters found to rename for manga {MangaId} ({PrimaryTitle}). Proceeding with title change only.",
                manga.Id,
                manga.PrimaryTitle
            );
        }

        // Step 2: Perform database operations in a transaction
        progress?.Report(
            new MangaRenameProgress(renameOperations.Count, 0, RenamePhase.Moving, null)
        );

        // Snapshot the tracked graph this transaction may touch before it starts: a failed
        // save/commit restores the caller's graph in place so no half-applied title change or
        // interceptor-bumped timestamp lingers dirty on the shared tracker. Unrelated unsaved
        // edits are captured too and preserved by the restore.
        TitleTransactionGraphSnapshot graphSnapshot = CaptureTitleTransactionGraphSnapshot(
            manga,
            renameOperations
        );

        string expectedOldTitle = manga.PrimaryTitle;
        int expectedTitleMangaId = manga.LibraryId != 0 ? manga.LibraryId : manga.Library.Id;
        string[] expectedTitleLibraryRoots = BuildLibraryRoots(manga.Library);
        Manga? committedManga = null;
        bool committedDatabaseGraphChanged = false;
        await using (ApplicationDbContext writeContext = CreateFreshDbContext())
        {
            await using IDbContextTransaction transaction =
                await writeContext.Database.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    cancellationToken
                );
            bool transactionCommitted = false;
            try
            {
                committedManga = await writeContext
                    .MangaSeries.Include(m => m.Library)
                    .Include(m => m.OtherTitles)
                    .Include(m => m.Chapters)
                    .FirstOrDefaultAsync(m => m.Id == manga.Id, cancellationToken);
                ValidateTitleTransactionInputs(
                    committedManga,
                    freshChapters,
                    renameOperations,
                    expectedOldTitle,
                    expectedTitleMangaId,
                    expectedTitleLibraryRoots
                );

                // Update manga title on the dedicated write context.
                committedManga!.ChangePrimaryTitle(newTitle, addOldToAlternative);

                // Update chapter relative paths in the database.
                var freshChaptersById = committedManga.Chapters.ToDictionary(c => c.Id);
                foreach (var operation in renameOperations)
                {
                    freshChaptersById[operation.Chapter.Id].RelativePath =
                        operation.NewRelativePath;
                }

                committedDatabaseGraphChanged = LibraryGraphMutationVersioning.HasGraphChanges(
                    writeContext
                );

                // Save all database changes.
                await writeContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                transactionCommitted = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception rollbackEx)
                {
                    logger.LogWarning(
                        rollbackEx,
                        "Failed to roll back database transaction after cancellation during manga rename."
                    );
                }

                TryRestoreTitleTransactionGraph(manga, graphSnapshot, "cancellation");

                throw;
            }
            catch (Exception ex)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception rollbackEx)
                {
                    // A rollback failure must not mask the original failure that triggered this catch.
                    logger.LogWarning(
                        rollbackEx,
                        "Failed to roll back database transaction after a failure during manga rename; the original failure is preserved."
                    );
                }

                TryRestoreTitleTransactionGraph(manga, graphSnapshot, "a database failure");
                logger.LogError(
                    ex,
                    "Database transaction failed during manga rename. Rolling back."
                );
                return RenameResult.Cancelled;
            }

            if (transactionCommitted)
            {
                // The committed title/relative-path rows are the first library graph mutation of
                // this rename epoch; mark before any filesystem mutation so the version advances
                // even on a partial outcome while the library gate is still held. A no-op save
                // publishes nothing here (only a later actual directory deletion below may mark
                // the session).
                if (committedDatabaseGraphChanged)
                {
                    renameSession.MarkMutationStarting();
                }

                if (
                    !ApplyCommittedTitleGraphToTrackedGraph(
                        manga,
                        committedManga!,
                        renameOperations,
                        freshChapters
                    )
                )
                {
                    // The title transaction is already committed: keep the file moves/recovery
                    // going and let integrity recovery reconcile the caller's tracked graph.
                    requiresIntegrityRecovery = true;
                }
            }
        }

        // Step 3: If database transaction succeeded, perform file operations. Everything after the
        // committed transaction is guarded so a cancellation that escapes before or between the
        // per-chapter handling (for example from the owned-title query) still marks and enqueues
        // integrity recovery before the OCE propagates.
        var movedChapters = 0;
        bool cancellationRequested = false;
        try
        {
            IReadOnlyCollection<string> ownedSeriesTitles = await LoadOwnedSeriesTitlesFreshAsync(
                manga,
                manga.Id,
                logger,
                cancellationToken,
                newTitle
            );
            foreach (var operation in renameOperations)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    // The title/path transaction is already committed; schedule recovery before
                    // propagating cancellation so remaining files are reconciled.
                    requiresIntegrityRecovery = true;
                    cancellationRequested = true;
                    break;
                }

                if (
                    protectedOriginals is null
                    || protectedOriginals.IsStale
                    || !protectedOriginals.IsChapterPathLookupUsable
                )
                {
                    logger.LogError(
                        "Stopping rename of manga {MangaId} ({PrimaryTitle}) before chapter {FileName} because the protected original archive snapshot is no longer usable; later chapters were not moved.",
                        manga.Id,
                        manga.PrimaryTitle,
                        operation.Chapter.FileName
                    );
                    protectedOriginals?.Invalidate();
                    protectedOriginals = null;
                    protectedOriginalsLost = true;
                    requiresIntegrityRecovery = true;
                    break;
                }

                movedChapters++;
                progress?.Report(
                    new MangaRenameProgress(
                        renameOperations.Count,
                        movedChapters,
                        RenamePhase.Moving,
                        operation.Chapter.FileName
                    )
                );

                var sourceDir = Path.GetDirectoryName(operation.CurrentPath);
                bool originalReady = false;

                try
                {
                    bool sourceExists =
                        fileSystem.FileExists(operation.CurrentPath)
                        || File.Exists(operation.CurrentPath);
                    bool targetExists =
                        fileSystem.FileExists(operation.NewPath) || File.Exists(operation.NewPath);

                    if (!sourceExists && targetExists)
                    {
                        // A concurrent mover/adopter already placed the original at the canonical path;
                        // reconcile its metadata without touching either file. The target must be proven
                        // distinct from every recorded original archive before its metadata is rewritten.
                        ArchiveDecision targetDecision = protectedOriginals.Evaluate(
                            operation.NewPath,
                            operation.Chapter.Id,
                            operationTargetsOwnOriginal: false,
                            logger
                        );
                        if (targetDecision.Action != ArchiveMutationDecision.Proceed)
                        {
                            throw new InvalidOperationException(targetDecision.Reason);
                        }

                        MetadataEnsureResult metadataResult =
                            await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                                metadataHandling,
                                logger,
                                operation.NewPath,
                                newTitle,
                                cancellationToken,
                                protectedOriginals,
                                operation.Chapter.Id,
                                operationTargetsOwnOriginal: false,
                                freshOriginalsLoader: null,
                                libraryRoots: renameLibraryRoots,
                                heldLibraryMutationBatch: renameBatch,
                                existingMetadata: null
                            );
                        if (!metadataResult.IsSatisfied)
                        {
                            throw new InvalidOperationException(
                                metadataResult.Reason ?? "metadata update failed"
                            );
                        }

                        OriginalArchiveIndex? adoptedOriginals = ApplyProtectedOriginalDelta(
                            protectedOriginals,
                            operation.Chapter.Id,
                            operation.CurrentPath,
                            operation.NewPath
                        );
                        protectedOriginals = adoptedOriginals;
                        if (adoptedOriginals is null)
                        {
                            logger.LogError(
                                "Chapter {FileName} was adopted at {TargetPath}, but the protected original archive snapshot could not be updated; stopping the rename and scheduling integrity recovery.",
                                operation.Chapter.FileName,
                                operation.NewPath
                            );
                            protectedOriginalsLost = true;
                            requiresIntegrityRecovery = true;
                        }
                        else
                        {
                            originalReady = true;
                            logger.LogInformation(
                                "Chapter {FileName} was already moved to {TargetPath} by a concurrent operation.",
                                operation.Chapter.FileName,
                                operation.NewPath
                            );
                            _ = chapterChangedNotifier.Notify(operation.Chapter, false);
                        }
                    }
                    else if (!sourceExists)
                    {
                        // The source vanished after pre-flight; leave a recovery signal for integrity.
                        logger.LogWarning(
                            "Chapter file {SourcePath} disappeared after rename pre-flight; cannot move it to {TargetPath}.",
                            operation.CurrentPath,
                            operation.NewPath
                        );
                        requiresIntegrityRecovery = true;
                    }
                    else if (targetExists)
                    {
                        // A concurrent rename created the target after pre-flight. Page-name equality is
                        // not enough to delete data: only a byte-for-byte identical duplicate may be
                        // removed. Anything else is preserved for integrity recovery.
                        if (
                            UpscaledChapterFileHelper.FilesAreByteIdentical(
                                operation.CurrentPath,
                                operation.NewPath
                            )
                        )
                        {
                            ArchiveDecision sourceDecision = protectedOriginals.Evaluate(
                                operation.CurrentPath,
                                operation.Chapter.Id,
                                operationTargetsOwnOriginal: true,
                                logger
                            );
                            ArchiveDecision targetDecision = protectedOriginals.Evaluate(
                                operation.NewPath,
                                operation.Chapter.Id,
                                operationTargetsOwnOriginal: false,
                                logger
                            );
                            if (
                                sourceDecision.Action != ArchiveMutationDecision.Proceed
                                || targetDecision.Action != ArchiveMutationDecision.Proceed
                            )
                            {
                                string reason =
                                    sourceDecision.Action != ArchiveMutationDecision.Proceed
                                        ? sourceDecision.Reason
                                        : targetDecision.Reason;
                                logger.LogWarning(
                                    "Preserved byte-identical chapter file {SourcePath} and target {TargetPath} without deleting either or updating metadata: {Reason}",
                                    operation.CurrentPath,
                                    operation.NewPath,
                                    reason
                                );
                                requiresIntegrityRecovery = true;
                            }
                            else
                            {
                                // The duplicate-delete boundary invalidates the snapshot it is handed
                                // (this deletion changes the set of original archives), so hand it an
                                // independent delta-derived instance and apply the verified move to the
                                // working snapshot afterwards.
                                OriginalArchiveIndex? deleteOriginals =
                                    TryDeriveIndependentSnapshot(
                                        protectedOriginals,
                                        operation.Chapter.Id,
                                        operation.CurrentPath
                                    );
                                if (
                                    deleteOriginals is null
                                    || !ArchiveMutationBoundary.TryDeleteDuplicateFile(
                                        operation.CurrentPath,
                                        operation.NewPath,
                                        logger,
                                        deleteOriginals,
                                        operation.Chapter.Id,
                                        operationTargetsOwnOriginal: true,
                                        cancellationToken: cancellationToken,
                                        preservedTargetTargetsOwnOriginal: false,
                                        libraryRoot: manga.Library.NotUpscaledLibraryPath,
                                        freshOriginalsLoader: null,
                                        heldLibraryBatch: renameBatch
                                    )
                                )
                                {
                                    // Same physical file through a symlinked directory/file alias, the
                                    // snapshot could not be derived, or the duplicate could not be
                                    // removed: preserve both, do not touch target metadata, and recover
                                    // later.
                                    logger.LogWarning(
                                        "Preserved byte-identical chapter file {SourcePath} and target {TargetPath} without deleting either or updating metadata because they could not be proven physically distinct or the duplicate could not be removed.",
                                        operation.CurrentPath,
                                        operation.NewPath
                                    );
                                    requiresIntegrityRecovery = true;
                                }
                                else
                                {
                                    OriginalArchiveIndex? duplicateOriginals =
                                        ApplyProtectedOriginalDelta(
                                            protectedOriginals,
                                            operation.Chapter.Id,
                                            operation.CurrentPath,
                                            operation.NewPath
                                        );
                                    protectedOriginals = duplicateOriginals;
                                    if (duplicateOriginals is null)
                                    {
                                        logger.LogError(
                                            "Removed the byte-identical duplicate {SourcePath} for chapter {FileName}, but the protected original archive snapshot could not be updated; stopping the rename and scheduling integrity recovery.",
                                            operation.CurrentPath,
                                            operation.Chapter.FileName
                                        );
                                        protectedOriginalsLost = true;
                                        requiresIntegrityRecovery = true;
                                    }
                                    else
                                    {
                                        MetadataEnsureResult metadataResult =
                                            await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                                                metadataHandling,
                                                logger,
                                                operation.NewPath,
                                                newTitle,
                                                cancellationToken,
                                                duplicateOriginals,
                                                operation.Chapter.Id,
                                                operationTargetsOwnOriginal: true,
                                                freshOriginalsLoader: null,
                                                libraryRoots: renameLibraryRoots,
                                                heldLibraryMutationBatch: renameBatch,
                                                existingMetadata: operation.ExistingMetadata
                                            );
                                        if (!metadataResult.IsSatisfied)
                                        {
                                            throw new InvalidOperationException(
                                                metadataResult.Reason ?? "metadata update failed"
                                            );
                                        }

                                        originalReady = true;
                                        _ = chapterChangedNotifier.Notify(operation.Chapter, false);
                                    }
                                }
                            }
                        }
                        else
                        {
                            logger.LogError(
                                "Chapter file already exists at target path: {TargetPath} and its bytes differ from {SourcePath}. Leaving both files untouched.",
                                operation.NewPath,
                                operation.CurrentPath
                            );
                            requiresIntegrityRecovery = true;
                        }
                    }
                    else
                    {
                        // Update metadata in the source file before moving. This writes the chapter's own
                        // original, so the index must prove the path is that chapter's original and
                        // distinct from every other chapter's original; a failed update is never success.
                        MetadataEnsureResult originalMetadataResult =
                            await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                                metadataHandling,
                                logger,
                                operation.CurrentPath,
                                newTitle,
                                cancellationToken,
                                protectedOriginals,
                                operation.Chapter.Id,
                                operationTargetsOwnOriginal: true,
                                freshOriginalsLoader: null,
                                libraryRoots: renameLibraryRoots,
                                heldLibraryMutationBatch: renameBatch,
                                existingMetadata: operation.ExistingMetadata
                            );
                        if (!originalMetadataResult.IsSatisfied)
                        {
                            throw new InvalidOperationException(
                                $"Metadata update failed for original chapter file '{operation.CurrentPath}': {originalMetadataResult.Reason}"
                            );
                        }

                        cancellationToken.ThrowIfCancellationRequested();

                        var targetDir = Path.GetDirectoryName(operation.NewPath);
                        bool createdTargetDirectory = false;
                        if (targetDir != null && !Directory.Exists(targetDir))
                        {
                            fileSystem.CreateDirectory(targetDir);
                            createdTargetDirectory = true;
                        }

                        try
                        {
                            // Move the main chapter file through the held-library-gate boundary: it
                            // re-validates the source as this chapter's own original and the target as
                            // distinct from every other protected original inside the alias-aware
                            // gate, never overwrites, and verifies the resulting state. A verified
                            // success keeps the working snapshot current so the per-chapter delta below
                            // updates it in constant work instead of rebuilding the whole index.
                            ArchiveDecision moveDecision =
                                await ArchiveMutationBoundary.MoveFileWithHeldLibraryGateAsync(
                                    renameBatch,
                                    fileSystem,
                                    operation.CurrentPath,
                                    operation.NewPath,
                                    notUpscaledLibraryRoot,
                                    logger,
                                    protectedOriginals,
                                    operation.Chapter.Id,
                                    operationTargetsOwnOriginal: false,
                                    cancellationToken,
                                    sourceProtection: ArchiveMutationProtectionMode.OwnOriginal,
                                    targetProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct,
                                    invalidateProtectedOriginals: true,
                                    preserveProtectedOriginalsOnVerifiedSuccess: true
                                );
                            if (moveDecision.Action != ArchiveMutationDecision.Proceed)
                            {
                                throw new InvalidOperationException(
                                    $"Failed to move original chapter file '{operation.CurrentPath}' to '{operation.NewPath}': {moveDecision.Reason}"
                                );
                            }
                        }
                        catch
                        {
                            CleanupEmptyTargetDirectory(
                                targetDir,
                                createdTargetDirectory,
                                logger,
                                renameLibraryRoots,
                                renameBatch.MarkMutationStarting
                            );
                            throw;
                        }

                        OriginalArchiveIndex? movedOriginals = ApplyProtectedOriginalDelta(
                            protectedOriginals,
                            operation.Chapter.Id,
                            operation.CurrentPath,
                            operation.NewPath
                        );
                        protectedOriginals = movedOriginals;
                        if (movedOriginals is null)
                        {
                            logger.LogError(
                                "Moved chapter {FileName} to {TargetPath}, but the protected original archive snapshot could not be updated; stopping the rename and scheduling integrity recovery.",
                                operation.Chapter.FileName,
                                operation.NewPath
                            );
                            protectedOriginalsLost = true;
                            requiresIntegrityRecovery = true;
                        }
                        else
                        {
                            originalReady = true;
                            _ = chapterChangedNotifier.Notify(operation.Chapter, false);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    requiresIntegrityRecovery = true;
                    cancellationRequested = true;
                    logger.LogWarning(
                        "Cancelled while moving chapter {FileName} from {SourcePath} to {TargetPath}. Database changes have been committed.",
                        operation.Chapter.FileName,
                        operation.CurrentPath,
                        operation.NewPath
                    );
                }
                catch (Exception ex)
                {
                    requiresIntegrityRecovery = true;
                    logger.LogError(
                        ex,
                        "Failed to move chapter {FileName} from {SourcePath} to {TargetPath}. Database changes have been committed.",
                        operation.Chapter.FileName,
                        operation.CurrentPath,
                        operation.NewPath
                    );
                }

                if (cancellationRequested || protectedOriginalsLost)
                {
                    break;
                }

                if (!originalReady)
                {
                    // The original did not reach the canonical path. Never move the upscaled archive in
                    // this state. Only roll the row back to the old path when the old original still
                    // exists; otherwise the row stays canonical and the old upscale is left untouched
                    // (recovery may drop the dead row, but the preserved old archive remains intact).
                    requiresIntegrityRecovery = true;
                    bool oldOriginalStillExists =
                        File.Exists(operation.CurrentPath)
                        || fileSystem.FileExists(operation.CurrentPath);
                    if (oldOriginalStillExists)
                    {
                        bool restored = await TryRestoreChapterRelativePathAsync(
                            operation.Chapter,
                            operation.CurrentRelativePath
                        );
                        if (!restored)
                        {
                            logger.LogError(
                                "Chapter {FileName} relative path rollback failed; chapter {ChapterId} remains at canonical path {RelativePath} while the preserved original is at {SourcePath}. Old upscaled archive {UpscaledPath} was left untouched for manual/integrity recovery.",
                                operation.Chapter.FileName,
                                operation.Chapter.Id,
                                operation.Chapter.RelativePath,
                                operation.CurrentPath,
                                operation.CurrentUpscaledPath
                            );
                        }
                    }
                    else
                    {
                        logger.LogError(
                            "Original chapter file {SourcePath} did not reach canonical target {TargetPath} and no preserved old original exists; leaving chapter {ChapterId} at relative path {RelativePath} and leaving old upscaled archive {UpscaledPath} untouched for integrity recovery.",
                            operation.CurrentPath,
                            operation.NewPath,
                            operation.Chapter.Id,
                            operation.Chapter.RelativePath,
                            operation.CurrentUpscaledPath
                        );
                    }
                }
                else if (operation.CurrentUpscaledPath != null && operation.NewUpscaledPath != null)
                {
                    // Handle upscaled file independently of the original move: a failure on one must not
                    // strand the other under the old title. Hand the helper an independent snapshot so a
                    // failed upscaled reconciliation can only invalidate that instance and never poisons
                    // the working snapshot needed for later chapters.
                    OriginalArchiveIndex? upscaledOriginals = TryDeriveIndependentSnapshot(
                        protectedOriginals,
                        operation.Chapter.Id,
                        operation.NewPath
                    );
                    if (upscaledOriginals is null)
                    {
                        requiresIntegrityRecovery = true;
                        logger.LogError(
                            "Could not prepare a protected original archive snapshot for upscaled reconciliation of chapter {FileName}; skipping the upscaled move and scheduling integrity recovery.",
                            operation.Chapter.FileName
                        );
                    }
                    else
                    {
                        try
                        {
                            UpscaledFileReconciliationResult moveResult =
                                await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                                    fileSystem,
                                    metadataHandling,
                                    logger,
                                    operation.Chapter,
                                    operation.CurrentUpscaledPath,
                                    operation.NewUpscaledPath,
                                    newTitle,
                                    cancellationToken,
                                    ownedSeriesTitles,
                                    upscaledOriginals,
                                    heldLibraryBatch: renameBatch,
                                    freshOriginalsLoader: null,
                                    preserveProtectedOriginalsOnVerifiedSuccess: true
                                );
                            bool handled =
                                moveResult.IsSatisfied
                                && !string.IsNullOrWhiteSpace(moveResult.FinalPath)
                                && ArchiveFileSafety.PathsAreExactlyEqual(
                                    moveResult.FinalPath,
                                    operation.NewUpscaledPath
                                );
                            if (handled)
                            {
                                _ = chapterChangedNotifier.Notify(operation.Chapter, true);
                            }

                            bool upscaledTargetExists =
                                fileSystem.FileExists(operation.NewUpscaledPath)
                                || File.Exists(operation.NewUpscaledPath);
                            if (!handled || moveResult.RecoveryNeeded || !upscaledTargetExists)
                            {
                                requiresIntegrityRecovery = true;
                            }

                            if (!handled && moveResult.Reason is not null)
                            {
                                logger.LogWarning(
                                    "Upscaled chapter {FileName} at {SourcePath} was not reconciled to {TargetPath}: {Reason}",
                                    operation.Chapter.FileName,
                                    operation.CurrentUpscaledPath,
                                    operation.NewUpscaledPath,
                                    moveResult.Reason
                                );
                            }
                        }
                        catch (OperationCanceledException)
                            when (cancellationToken.IsCancellationRequested)
                        {
                            requiresIntegrityRecovery = true;
                            cancellationRequested = true;
                            logger.LogWarning(
                                "Cancelled while moving upscaled chapter {FileName} from {SourcePath} to {TargetPath}. Database changes have been committed.",
                                operation.Chapter.FileName,
                                operation.CurrentUpscaledPath,
                                operation.NewUpscaledPath
                            );
                        }
                        catch (Exception ex)
                        {
                            requiresIntegrityRecovery = true;
                            logger.LogError(
                                ex,
                                "Failed to move upscaled chapter {FileName} from {SourcePath} to {TargetPath}. Database changes have been committed.",
                                operation.Chapter.FileName,
                                operation.CurrentUpscaledPath,
                                operation.NewUpscaledPath
                            );
                        }
                    }
                }

                // Clean up only the directories this chapter's move emptied (walking upward), never a
                // recursive sweep of the library tree, which could delete unrelated empty directories.
                if (sourceDir != null)
                {
                    EmptyDirectoryCleanup.DeleteEmptyParents(
                        sourceDir,
                        logger,
                        renameLibraryRoots,
                        renameSession.MarkMutationStarting
                    );
                }

                if (operation.CurrentUpscaledPath != null)
                {
                    string? upscaledSourceDir = Path.GetDirectoryName(
                        operation.CurrentUpscaledPath
                    );
                    if (
                        upscaledSourceDir != null
                        && (
                            sourceDir is null
                            || !ArchiveFileSafety.PathsAreExactlyEqual(upscaledSourceDir, sourceDir)
                        )
                    )
                    {
                        EmptyDirectoryCleanup.DeleteEmptyParents(
                            upscaledSourceDir,
                            logger,
                            renameLibraryRoots,
                            renameSession.MarkMutationStarting
                        );
                    }
                }

                if (cancellationRequested || protectedOriginalsLost)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            requiresIntegrityRecovery = true;
            cancellationRequested = true;
        }

        // Best-effort recovery signal when a post-commit file operation left files stranded or
        // differing; the integrity checker owns reconciling the library state.
        if (requiresIntegrityRecovery)
        {
            await TryEnqueueIntegrityRecoveryAsync(manga.Library);
        }

        if (cancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(cancellationToken);
        }

        progress?.Report(
            new MangaRenameProgress(
                renameOperations.Count,
                renameOperations.Count,
                RenamePhase.Completed,
                null
            )
        );

        return RenameResult.Ok;
    }

    /// <inheritdoc />
    public async Task ChangeChapterTitle(
        Chapter chapter,
        string newTitle,
        CancellationToken cancellationToken = default
    )
    {
        await using (ApplicationDbContext freshGraphContext = CreateFreshDbContext())
        {
            Chapter? freshChapter = await freshGraphContext
                .Chapters.AsNoTracking()
                .Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == chapter.Id, cancellationToken);
            if (freshChapter is null)
            {
                logger.LogWarning(
                    "Refusing to update chapter {ChapterId} metadata: the chapter row no longer exists.",
                    chapter.Id
                );
                return;
            }

            Manga? callerManga = chapter.Manga;
            SyncTrackedScalarFromFresh(chapter, nameof(Chapter.FileName), freshChapter.FileName);
            SyncTrackedScalarFromFresh(
                chapter,
                nameof(Chapter.RelativePath),
                freshChapter.RelativePath
            );
            SyncTrackedScalarFromFresh(
                chapter,
                nameof(Chapter.IsUpscaled),
                freshChapter.IsUpscaled
            );
            SyncTrackedScalarFromFresh(
                chapter,
                nameof(Chapter.UpscalerProfileId),
                freshChapter.UpscalerProfileId
            );
            SyncTrackedScalarFromFresh(chapter, nameof(Chapter.MangaId), freshChapter.MangaId);
            if (freshChapter.Manga is null)
            {
                chapter.Manga = null!;
            }
            else if (callerManga is not null && callerManga.Id == freshChapter.MangaId)
            {
                await ApplyFreshMangaAndLibraryAsync(
                    callerManga,
                    freshChapter.Manga,
                    freshGraphContext,
                    cancellationToken
                );
                chapter.Manga = callerManga;
            }
            else
            {
                // The chapter moved to a different manga: never apply the fresh manga's values to
                // the old tracked entity the caller still references.
                Manga? trackedTarget = dbContext.MangaSeries.Local.FirstOrDefault(m =>
                    m.Id == freshChapter.MangaId
                );
                Manga targetManga;
                if (trackedTarget is not null)
                {
                    // Reuse the caller's tracked target, refreshing its scalars and resolving its
                    // Library navigation from the fresh graph: the tracked instance may have been
                    // loaded without its Library, which would otherwise silently look library-less.
                    await ApplyFreshMangaAndLibraryAsync(
                        trackedTarget,
                        freshChapter.Manga,
                        freshGraphContext,
                        cancellationToken
                    );
                    targetManga = trackedTarget;
                }
                else
                {
                    targetManga = freshChapter.Manga;
                    // Avoid dragging the no-tracking chapter instance (or its sibling chapters)
                    // into the caller's tracker when the target manga graph is attached, and reuse
                    // an already tracked library instance so attaching the target cannot collide
                    // with it by key.
                    targetManga.Chapters.Clear();
                    if (targetManga.Library is not null)
                    {
                        Library? trackedLibrary = dbContext.Libraries.Local.FirstOrDefault(
                            library => library.Id == targetManga.Library.Id
                        );
                        if (trackedLibrary is not null)
                        {
                            targetManga.Library = trackedLibrary;
                        }
                    }

                    dbContext.MangaSeries.Attach(targetManga);
                }

                chapter.Manga = targetManga;
            }
        }

        Library? library = chapter.Manga?.Library;
        if (library is null)
        {
            logger.LogWarning(
                "Refusing to update chapter {ChapterId} metadata: the chapter has no library.",
                chapter.Id
            );
            return;
        }

        if (
            !await TryRecoverPendingMergeJournalsAsync(
                library,
                $"update chapter {chapter.Id} title",
                cancellationToken,
                [chapter],
                [chapter.Manga?.PrimaryTitle]
            )
        )
        {
            return;
        }

        bool metadataWritten = false;
        try
        {
            string[] libraryRoots = BuildLibraryRoots(library);
            if (libraryRoots.Length == 0)
            {
                logger.LogWarning(
                    "Refusing to update chapter {ChapterId} metadata because the library has no configured root to synchronise library mutations for.",
                    chapter.Id
                );
                return;
            }

            // Load the versioned original archive index once, under the held library gate, so a
            // duplicate full scan is not performed before acquiring the session.
            LibraryMutationSession? acquiredSession = await LibraryMutationSession.TryAcquireAsync(
                libraryRoots,
                snapshot: null,
                freshOriginalsLoader: token => LoadFreshOriginalArchiveIndexAsync(library, token),
                logger,
                cancellationToken
            );
            if (acquiredSession is null)
            {
                logger.LogWarning(
                    "Refusing to update chapter {ChapterId} metadata because a fresh versioned original archive index could not be validated under the library mutation gate. No metadata was changed.",
                    chapter.Id
                );
                return;
            }

            await using LibraryMutationSession mutationSession = acquiredSession;
            OriginalArchiveIndex protectedOriginals = mutationSession.Index;

            // Re-read the chapter row under the held gate: a merge/revert that committed while this
            // metadata update waited must not be followed through a stale path/row.
            await using ApplicationDbContext freshMetadataContext = CreateFreshDbContext();
            ApplicationDbContext metadataQueryContext = freshMetadataContext;
            Chapter? freshMetadataChapter = await metadataQueryContext
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == chapter.Id, CancellationToken.None);
            if (freshMetadataChapter is null || freshMetadataChapter.MangaId != chapter.MangaId)
            {
                logger.LogWarning(
                    "Refusing to update chapter {ChapterId} metadata because the chapter row changed or disappeared under the library mutation gate.",
                    chapter.Id
                );
                return;
            }

            SyncTrackedScalarFromFresh(
                chapter,
                nameof(Chapter.FileName),
                freshMetadataChapter.FileName
            );
            SyncTrackedScalarFromFresh(
                chapter,
                nameof(Chapter.RelativePath),
                freshMetadataChapter.RelativePath
            );
            SyncTrackedScalarFromFresh(
                chapter,
                nameof(Chapter.IsUpscaled),
                freshMetadataChapter.IsUpscaled
            );
            SyncTrackedScalarFromFresh(
                chapter,
                nameof(Chapter.UpscalerProfileId),
                freshMetadataChapter.UpscalerProfileId
            );

            Manga? freshMetadataManga = await metadataQueryContext
                .MangaSeries.AsNoTracking()
                .Include(m => m.Library)
                .FirstOrDefaultAsync(
                    m => m.Id == freshMetadataChapter.MangaId,
                    CancellationToken.None
                );
            if (freshMetadataManga is not null && chapter.Manga is not null)
            {
                await ApplyFreshMangaAndLibraryAsync(
                    chapter.Manga,
                    freshMetadataManga,
                    metadataQueryContext,
                    CancellationToken.None
                );
                library = chapter.Manga.Library;
                if (
                    library is null
                    || !BuildLibraryRoots(library)
                        .SequenceEqual(libraryRoots, StringComparer.Ordinal)
                )
                {
                    logger.LogWarning(
                        "Refusing to update chapter {ChapterId} metadata because its library changed while waiting for the library mutation gate. No metadata was changed.",
                        chapter.Id
                    );
                    return;
                }
            }

            // The original archive is this chapter's own original: the index must prove the path
            // matches that chapter's recorded original and is distinct from every other chapter's
            // originals before its metadata is rewritten.
            bool originalWritten = await TryWriteChapterTitleMetadataAsync(
                mutationSession,
                libraryRoots,
                chapter,
                chapter.NotUpscaledFullPath,
                newTitle,
                operationTargetsOwnOriginal: true,
                cancellationToken: cancellationToken
            );
            if (!originalWritten)
            {
                return;
            }

            metadataWritten = true;

            if (chapter.IsUpscaled && chapter.UpscaledFullPath == null)
            {
                logger.LogWarning(
                    "Upscaled chapter file not found: {ChapterPath}",
                    chapter.UpscaledFullPath
                );
                return;
            }

            bool hasUpscaledFile =
                chapter.UpscaledFullPath != null
                && (
                    chapter.IsUpscaled
                    || File.Exists(chapter.UpscaledFullPath)
                    || fileSystem.FileExists(chapter.UpscaledFullPath)
                );

            if (hasUpscaledFile)
            {
                bool rootsAliased =
                    (
                        await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                            library.NotUpscaledLibraryPath,
                            library.UpscaledLibraryPath,
                            logger,
                            cancellationToken
                        )
                    ).Action != ArchiveMutationDecision.Proceed;
                string upscaledPath = chapter.UpscaledFullPath!;
                bool upscaledAliasesOriginal =
                    ArchiveFileSafety.ClassifyPathIdentity(
                        chapter.NotUpscaledFullPath,
                        upscaledPath
                    ) != PathIdentity.Different;
                // An upscaled path that resolves to any recorded original (including an internal
                // symlink pointing at another chapter's original) must never be rewritten.
                ArchiveDecision upscaledOriginalDecision = protectedOriginals.Evaluate(
                    upscaledPath,
                    chapter.Id,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                if (
                    rootsAliased
                    || upscaledAliasesOriginal
                    || upscaledOriginalDecision.Action != ArchiveMutationDecision.Proceed
                )
                {
                    logger.LogWarning(
                        "Refusing to update upscaled chapter metadata at {UpscaledPath} for chapter {ChapterId} because its path aliases the original chapter {OriginalPath} (library roots aliased: {RootsAliased}, protected original refusal: {ProtectedReason}). The original metadata was updated once at {OriginalPath}; the aliased upscaled path was left untouched to avoid rewriting the original through an alias.",
                        upscaledPath,
                        chapter.Id,
                        chapter.NotUpscaledFullPath,
                        rootsAliased,
                        upscaledOriginalDecision.Action != ArchiveMutationDecision.Proceed
                            ? upscaledOriginalDecision.Reason
                            : "none",
                        chapter.NotUpscaledFullPath
                    );
                }
                else
                {
                    // The upscaled file exists on disk even when the row is not marked upscaled;
                    // keep its ComicInfo.xml in sync with the chapter title too.
                    bool upscaledWritten = await TryWriteChapterTitleMetadataAsync(
                        mutationSession,
                        libraryRoots,
                        chapter,
                        upscaledPath,
                        newTitle,
                        operationTargetsOwnOriginal: false,
                        cancellationToken: cancellationToken
                    );
                    if (upscaledWritten)
                    {
                        metadataWritten = true;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (metadataWritten && library is not null)
            {
                // The original (and possibly the upscaled) metadata write already happened; leave
                // a recovery signal so a cancelled partial metadata update is reconciled.
                try
                {
                    await TryEnqueueIntegrityRecoveryAsync(library);
                }
                catch (Exception recoveryEx)
                {
                    logger.LogWarning(
                        recoveryEx,
                        "Could not enqueue library integrity recovery after cancelling chapter {ChapterId} metadata update; the partial metadata write remains for the integrity checker.",
                        chapter.Id
                    );
                }
            }

            throw;
        }
        catch (XmlException ex)
        {
            logger.LogWarning(
                ex,
                "Error parsing ComicInfo XML for chapter {ChapterId} ({ChapterPath})",
                chapter.Id,
                chapter.RelativePath
            );
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error updating metadata for chapter {ChapterId} ({ChapterPath})",
                chapter.Id,
                chapter.RelativePath
            );
        }
    }

    /// <inheritdoc />
    public async Task<ChapterRenameResult> RenameChapterFileAsync(
        Chapter chapter,
        string newFileName,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(chapter);
        cancellationToken.ThrowIfCancellationRequested();

        if (
            string.IsNullOrWhiteSpace(newFileName)
            || newFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || newFileName.IndexOfAny(['/', '\\']) >= 0
            || !string.Equals(Path.GetFileName(newFileName), newFileName, StringComparison.Ordinal)
        )
        {
            return new ChapterRenameResult(ChapterRenameStatus.InvalidFileName);
        }

        Manga? manga = null;
        Library? library = null;
        ChapterRenameResult? graphFailure = null;
        // Validate tracked state synchronously without letting auto-detect fixup attach a detached
        // navigation, then perform the awaited navigation loads with the tracker's default
        // auto-detect behaviour (never disabled across awaits).
        RenameTrackedGraphState graphState = ReadRenameTrackedGraphState(chapter);
        if (!IsTrackedExistingState(graphState.ChapterState))
        {
            EntityState chapterState = graphState.ChapterState;
            string reason =
                chapterState == EntityState.Detached
                    ? "the chapter is not tracked by the database context, so the renamed row could not be confirmed as persisted"
                    : $"the chapter is tracked in state {chapterState}, which is not an existing persisted row";
            logger.LogError(
                "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                chapter.Id,
                newFileName,
                reason
            );
            graphFailure = new ChapterRenameResult(
                chapterState == EntityState.Detached
                    ? ChapterRenameStatus.DetachedEntity
                    : ChapterRenameStatus.Refused,
                reason
            );
        }
        else
        {
            try
            {
                if (graphState.Manga is null)
                {
                    await dbContext
                        .Entry(chapter)
                        .Reference(c => c.Manga)
                        .LoadAsync(cancellationToken);
                    graphState = ReadRenameTrackedGraphState(chapter);
                }

                manga = graphState.Manga;
                if (manga is null)
                {
                    graphFailure = new ChapterRenameResult(ChapterRenameStatus.MissingLibrary);
                }
                else if (
                    graphState.MangaState is not { } mangaState
                    || !IsTrackedExistingState(mangaState)
                )
                {
                    EntityState currentMangaState = graphState.MangaState ?? EntityState.Detached;
                    string reason =
                        currentMangaState == EntityState.Detached
                            ? "the chapter's manga navigation is not tracked by the database context, so the chapter's library cannot be reliably resolved"
                            : $"the chapter's manga is tracked in state {currentMangaState}, which is not an existing persisted row";
                    logger.LogError(
                        "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                        chapter.Id,
                        newFileName,
                        reason
                    );
                    graphFailure = new ChapterRenameResult(
                        currentMangaState == EntityState.Detached
                            ? ChapterRenameStatus.DetachedEntity
                            : ChapterRenameStatus.Refused,
                        reason
                    );
                }
                else if (chapter.MangaId != 0 && manga.Id != 0 && chapter.MangaId != manga.Id)
                {
                    string reason =
                        $"the chapter's manga navigation (id {manga.Id}) does not match its persisted manga id {chapter.MangaId}";
                    logger.LogError(
                        "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                        chapter.Id,
                        newFileName,
                        reason
                    );
                    graphFailure = new ChapterRenameResult(ChapterRenameStatus.Refused, reason);
                }
                else
                {
                    if (manga.Library is null)
                    {
                        await dbContext
                            .Entry(manga)
                            .Reference(m => m.Library)
                            .LoadAsync(cancellationToken);
                        graphState = ReadRenameTrackedGraphState(chapter);
                        manga = graphState.Manga ?? manga;
                    }

                    library = graphState.Library;
                    if (library is null)
                    {
                        graphFailure = new ChapterRenameResult(ChapterRenameStatus.MissingLibrary);
                    }
                    else if (
                        graphState.LibraryState is not { } libraryState
                        || !IsTrackedExistingState(libraryState)
                    )
                    {
                        EntityState currentLibraryState = graphState.LibraryState
                            ?? EntityState.Detached;
                        string reason =
                            currentLibraryState == EntityState.Detached
                                ? "the chapter's library navigation is not tracked by the database context"
                                : $"the chapter's library is tracked in state {currentLibraryState}, which is not an existing persisted row";
                        logger.LogError(
                            "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                            chapter.Id,
                            newFileName,
                            reason
                        );
                        graphFailure = new ChapterRenameResult(
                            currentLibraryState == EntityState.Detached
                                ? ChapterRenameStatus.DetachedEntity
                                : ChapterRenameStatus.Refused,
                            reason
                        );
                    }
                    else if (
                        manga.LibraryId != 0
                        && library.Id != 0
                        && manga.LibraryId != library.Id
                    )
                    {
                        string reason =
                            $"the chapter's library navigation (id {library.Id}) does not match its persisted library id {manga.LibraryId}";
                        logger.LogError(
                            "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                            chapter.Id,
                            newFileName,
                            reason
                        );
                        graphFailure = new ChapterRenameResult(ChapterRenameStatus.Refused, reason);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string reason =
                    $"the chapter's manga/library graph could not be loaded: {ex.Message}";
                logger.LogError(
                    ex,
                    "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                    chapter.Id,
                    newFileName,
                    reason
                );
                graphFailure = new ChapterRenameResult(ChapterRenameStatus.Refused, reason);
            }
        }

        if (graphFailure is not null)
        {
            return graphFailure;
        }

        if (manga is null || library is null)
        {
            return new ChapterRenameResult(ChapterRenameStatus.MissingLibrary);
        }

        if (chapter.IsUpscaled && string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            return new ChapterRenameResult(ChapterRenameStatus.UpscaledPathNotConfigured);
        }

        ArchiveDecision rootDecision = string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
            ? new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                "the library has no upscaled root configured"
            )
            : await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
                logger,
                cancellationToken
            );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                chapter.Id,
                newFileName,
                rootDecision.Reason
            );
            return new ChapterRenameResult(ChapterRenameStatus.Refused, rootDecision.Reason);
        }

        if (
            ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(
                ChapterMergePendingRecovery.BuildRelevantJournalScopes(
                    library,
                    [chapter],
                    [manga.PrimaryTitle]
                )
            )
        )
        {
            ChapterMergePendingRecoverySummary renameRecovery;
            await using (ApplicationDbContext recoveryContext = CreateFreshDbContext())
            {
                renameRecovery = await ChapterMergePendingRecovery.RecoverLibraryAsync(
                    recoveryContext,
                    library,
                    logger,
                    cancellationToken,
                    postCommitRecoveryService is null ? null : postCommitRecoveryService.HandleAsync
                );
            }
            if (renameRecovery.NeedsAttention)
            {
                string refusal =
                    $"pending merge/revert journal recovery needs attention ({renameRecovery.ConflictReason})";
                logger.LogError(
                    "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                    chapter.Id,
                    newFileName,
                    refusal
                );
                return new ChapterRenameResult(ChapterRenameStatus.Refused, refusal);
            }
        }

        string mangaTitle = string.IsNullOrWhiteSpace(manga.PrimaryTitle)
            ? "Unknown_Series"
            : manga.PrimaryTitle;
        string targetRelativePath = ChapterArchivePath.Relative(mangaTitle, newFileName);
        if (
            !ChapterArchivePath.TryResolveForMutation(
                chapter,
                library.NotUpscaledLibraryPath,
                out string sourcePath,
                out string sourceError
            )
        )
        {
            return new ChapterRenameResult(ChapterRenameStatus.Refused, sourceError);
        }

        if (
            !ChapterArchivePath.TryResolveForMutation(
                library.NotUpscaledLibraryPath,
                targetRelativePath,
                out string targetPath,
                out string targetError
            )
        )
        {
            return new ChapterRenameResult(ChapterRenameStatus.Refused, targetError);
        }

        string? upscaledSourcePath = null;
        string? upscaledTargetPath = null;
        if (chapter.IsUpscaled)
        {
            string upscaledRoot = library.UpscaledLibraryPath!;
            if (
                !ChapterArchivePath.TryResolveForMutation(
                    chapter,
                    upscaledRoot,
                    out upscaledSourcePath,
                    out string upscaledSourceError
                )
            )
            {
                return new ChapterRenameResult(
                    ChapterRenameStatus.Refused,
                    upscaledSourceError,
                    OriginalPath: sourcePath,
                    TargetPath: targetPath
                );
            }

            if (
                !ChapterArchivePath.TryResolveForMutation(
                    upscaledRoot,
                    targetRelativePath,
                    out upscaledTargetPath,
                    out string upscaledTargetError
                )
            )
            {
                return new ChapterRenameResult(
                    ChapterRenameStatus.Refused,
                    upscaledTargetError,
                    OriginalPath: sourcePath,
                    TargetPath: targetPath,
                    UpscaledOriginalPath: upscaledSourcePath
                );
            }
        }

        string[] libraryRoots = BuildLibraryRoots(library);
        if (libraryRoots.Length == 0)
        {
            const string reason =
                "the library has no configured root to synchronise library mutations for";
            logger.LogError(
                "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                chapter.Id,
                newFileName,
                reason
            );
            return new ChapterRenameResult(ChapterRenameStatus.Refused, reason);
        }

        LibraryMutationSession? acquiredSession = await LibraryMutationSession.TryAcquireAsync(
            libraryRoots,
            snapshot: null,
            freshOriginalsLoader: token => LoadFreshOriginalArchiveIndexAsync(library, token),
            logger,
            cancellationToken
        );
        if (acquiredSession is null)
        {
            const string reason =
                "a current complete versioned original archive index could not be loaded under the library mutation gate";
            logger.LogError(
                "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                chapter.Id,
                newFileName,
                reason
            );
            return new ChapterRenameResult(
                ChapterRenameStatus.Refused,
                reason,
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        ChapterRenameResult result;
        await using (LibraryMutationSession session = acquiredSession)
        {
            // Reload the chapter/manga rows under the held gate. If a merge/revert committed while
            // this rename waited, the stale tracked row must not move a consumed file or resurrect
            // an old path; the fresh stored row and title are authoritative.
            await using ApplicationDbContext freshQueryContext = CreateFreshDbContext();
            Chapter? freshChapter = await freshQueryContext
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == chapter.Id, cancellationToken);
            Manga? freshManga = await freshQueryContext
                .MangaSeries.AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == manga.Id, cancellationToken);
            if (freshChapter is null || freshManga is null || freshChapter.MangaId != manga.Id)
            {
                const string reason =
                    "the chapter or manga row no longer exists in the expected state after waiting for the library mutation gate";
                logger.LogError(
                    "Refusing to rename chapter {ChapterId} file to '{NewFileName}': {Reason}. No files or metadata were changed.",
                    chapter.Id,
                    newFileName,
                    reason
                );
                return new ChapterRenameResult(
                    ChapterRenameStatus.Refused,
                    reason,
                    OriginalPath: sourcePath,
                    TargetPath: targetPath
                );
            }

            if (freshChapter.IsUpscaled && string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
            {
                return new ChapterRenameResult(ChapterRenameStatus.UpscaledPathNotConfigured);
            }

            RenameCallerGraphSnapshot callerSnapshot = CaptureRenameCallerGraphSnapshot(
                manga,
                chapter
            );
            bool callerGraphMutated = true;
            bool renameSucceeded = false;
            try
            {
                manga.PrimaryTitle = freshManga.PrimaryTitle;
                chapter.FileName = freshChapter.FileName;
                chapter.RelativePath = freshChapter.RelativePath;
                chapter.IsUpscaled = freshChapter.IsUpscaled;
                chapter.UpscalerProfileId = freshChapter.UpscalerProfileId;
                mangaTitle = string.IsNullOrWhiteSpace(manga.PrimaryTitle)
                    ? "Unknown_Series"
                    : manga.PrimaryTitle;
                targetRelativePath = ChapterArchivePath.Relative(mangaTitle, newFileName);
                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        chapter,
                        library.NotUpscaledLibraryPath,
                        out sourcePath,
                        out sourceError
                    )
                )
                {
                    return new ChapterRenameResult(ChapterRenameStatus.Refused, sourceError);
                }

                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        library.NotUpscaledLibraryPath,
                        targetRelativePath,
                        out targetPath,
                        out targetError
                    )
                )
                {
                    return new ChapterRenameResult(ChapterRenameStatus.Refused, targetError);
                }

                upscaledSourcePath = null;
                upscaledTargetPath = null;
                if (chapter.IsUpscaled)
                {
                    string upscaledRoot = library.UpscaledLibraryPath!;
                    if (
                        !ChapterArchivePath.TryResolveForMutation(
                            chapter,
                            upscaledRoot,
                            out upscaledSourcePath,
                            out string freshUpscaledSourceError
                        )
                    )
                    {
                        return new ChapterRenameResult(
                            ChapterRenameStatus.Refused,
                            freshUpscaledSourceError,
                            OriginalPath: sourcePath,
                            TargetPath: targetPath
                        );
                    }

                    if (
                        !ChapterArchivePath.TryResolveForMutation(
                            upscaledRoot,
                            targetRelativePath,
                            out upscaledTargetPath,
                            out string freshUpscaledTargetError
                        )
                    )
                    {
                        return new ChapterRenameResult(
                            ChapterRenameStatus.Refused,
                            freshUpscaledTargetError,
                            OriginalPath: sourcePath,
                            TargetPath: targetPath,
                            UpscaledOriginalPath: upscaledSourcePath
                        );
                    }
                }

                result = await RenameChapterFileUnderSessionAsync(
                    session,
                    chapter,
                    manga,
                    library,
                    mangaTitle,
                    newFileName,
                    targetRelativePath,
                    sourcePath,
                    targetPath,
                    upscaledSourcePath,
                    upscaledTargetPath,
                    libraryRoots,
                    cancellationToken
                );
                renameSucceeded = result.Succeeded;
            }
            finally
            {
                if (callerGraphMutated)
                {
                    if (renameSucceeded)
                    {
                        MarkRenameCallerGraphClean(manga, chapter);
                    }
                    else
                    {
                        RestoreRenameCallerGraph(callerSnapshot);
                    }
                }
            }
        }

        if (result.Succeeded)
        {
            _ = chapterChangedNotifier.Notify(chapter, false);
            if (chapter.IsUpscaled)
            {
                _ = chapterChangedNotifier.Notify(chapter, true);
            }
        }
        else if (
            result.RollbackFailed
            || result.UpscaledRollbackFailed
            || (result.OriginalMoved && !result.RolledBack)
        )
        {
            // The rename mutated files but no rollback restored the pre-rename state (or a moved
            // original was left unrolled): schedule integrity recovery so the checker reconciles
            // the archives. Best-effort; never changes the returned result. A successful rollback
            // (RolledBack without RollbackFailed) leaves the file system as it was and must not
            // enqueue a duplicate recovery.
            await TryEnqueueIntegrityRecoveryAsync(library);
        }

        return result;
    }

    private async Task<ChapterRenameResult> RenameChapterFileUnderSessionAsync(
        LibraryMutationSession session,
        Chapter chapter,
        Manga manga,
        Library library,
        string mangaTitle,
        string newFileName,
        string targetRelativePath,
        string sourcePath,
        string targetPath,
        string? upscaledSourcePath,
        string? upscaledTargetPath,
        string[] libraryRoots,
        CancellationToken cancellationToken
    )
    {
        string oldRelativePath = chapter.RelativePath;
        string oldFileName = chapter.FileName;
        int expectedRowMangaId = chapter.MangaId != 0 ? chapter.MangaId : manga.Id;
        bool expectedRowIsUpscaled = chapter.IsUpscaled;
        int? expectedRowUpscalerProfileId = chapter.UpscalerProfileId;
        // The working protected-original snapshot starts at the index loaded under the gate and is
        // updated only by per-chapter deltas for verified moves; it is never rebuilt from a mutable
        // entry list. A failed/ambiguous mutation invalidates it and rollback fails closed instead
        // of laundering the stale snapshot into a fresh one.
        OriginalArchiveIndex? protectedOriginals = session.Index;

        if (
            ArchiveFileSafety.ClassifyPathIdentity(sourcePath, targetPath) != PathIdentity.Different
        )
        {
            return new ChapterRenameResult(
                ChapterRenameStatus.Refused,
                $"the source '{sourcePath}' and target '{targetPath}' could not be proven distinct directory entries",
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        if (!FileOrEntryExists(fileSystem, sourcePath))
        {
            return new ChapterRenameResult(
                ChapterRenameStatus.Refused,
                $"the source chapter archive '{sourcePath}' does not exist",
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        if (EntryExists(fileSystem, targetPath))
        {
            return new ChapterRenameResult(
                ChapterRenameStatus.Refused,
                $"the target chapter archive '{targetPath}' already exists",
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        ArchiveDecision sourceDecision = session.Index.Evaluate(
            sourcePath,
            chapter.Id,
            operationTargetsOwnOriginal: true,
            logger
        );
        if (sourceDecision.Action != ArchiveMutationDecision.Proceed)
        {
            return new ChapterRenameResult(
                ChapterRenameStatus.Refused,
                sourceDecision.Reason,
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        ArchiveDecision targetDecision = session.Index.Evaluate(
            targetPath,
            chapter.Id,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (targetDecision.Action != ArchiveMutationDecision.Proceed)
        {
            return new ChapterRenameResult(
                ChapterRenameStatus.Refused,
                targetDecision.Reason,
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        if (chapter.IsUpscaled)
        {
            if (
                string.IsNullOrWhiteSpace(upscaledSourcePath)
                || string.IsNullOrWhiteSpace(upscaledTargetPath)
            )
            {
                return new ChapterRenameResult(
                    ChapterRenameStatus.UpscaledPathNotConfigured,
                    OriginalPath: sourcePath,
                    TargetPath: targetPath
                );
            }

            if (
                ArchiveFileSafety.ClassifyPathIdentity(upscaledSourcePath, upscaledTargetPath)
                != PathIdentity.Different
            )
            {
                return new ChapterRenameResult(
                    ChapterRenameStatus.Refused,
                    $"the upscaled source '{upscaledSourcePath}' and target '{upscaledTargetPath}' could not be proven distinct directory entries",
                    OriginalPath: sourcePath,
                    TargetPath: targetPath,
                    UpscaledOriginalPath: upscaledSourcePath,
                    UpscaledTargetPath: upscaledTargetPath
                );
            }

            if (!FileOrEntryExists(fileSystem, upscaledSourcePath))
            {
                return new ChapterRenameResult(
                    ChapterRenameStatus.Refused,
                    $"the upscaled source chapter archive '{upscaledSourcePath}' does not exist",
                    OriginalPath: sourcePath,
                    TargetPath: targetPath,
                    UpscaledOriginalPath: upscaledSourcePath,
                    UpscaledTargetPath: upscaledTargetPath
                );
            }

            if (EntryExists(fileSystem, upscaledTargetPath))
            {
                return new ChapterRenameResult(
                    ChapterRenameStatus.Refused,
                    $"the upscaled target chapter archive '{upscaledTargetPath}' already exists",
                    OriginalPath: sourcePath,
                    TargetPath: targetPath,
                    UpscaledOriginalPath: upscaledSourcePath,
                    UpscaledTargetPath: upscaledTargetPath
                );
            }

            ArchiveDecision upscaledSourceDecision = session.Index.Evaluate(
                upscaledSourcePath,
                chapter.Id,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (upscaledSourceDecision.Action != ArchiveMutationDecision.Proceed)
            {
                return new ChapterRenameResult(
                    ChapterRenameStatus.Refused,
                    upscaledSourceDecision.Reason,
                    OriginalPath: sourcePath,
                    TargetPath: targetPath,
                    UpscaledOriginalPath: upscaledSourcePath,
                    UpscaledTargetPath: upscaledTargetPath
                );
            }

            ArchiveDecision upscaledTargetDecision = session.Index.Evaluate(
                upscaledTargetPath,
                chapter.Id,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (upscaledTargetDecision.Action != ArchiveMutationDecision.Proceed)
            {
                return new ChapterRenameResult(
                    ChapterRenameStatus.Refused,
                    upscaledTargetDecision.Reason,
                    OriginalPath: sourcePath,
                    TargetPath: targetPath,
                    UpscaledOriginalPath: upscaledSourcePath,
                    UpscaledTargetPath: upscaledTargetPath
                );
            }
        }

        string? targetDirectory = Path.GetDirectoryName(targetPath);
        bool createdTargetDirectory = false;
        if (targetDirectory is not null && !Directory.Exists(targetDirectory))
        {
            try
            {
                session.MarkMutationStarting();
                fileSystem.CreateDirectory(targetDirectory);
                createdTargetDirectory = true;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to create target directory '{TargetDirectory}' for renamed chapter {ChapterId}.",
                    targetDirectory,
                    chapter.Id
                );
                return new ChapterRenameResult(
                    ChapterRenameStatus.Failed,
                    ex.Message,
                    OriginalPath: sourcePath,
                    TargetPath: targetPath,
                    UpscaledOriginalPath: upscaledSourcePath,
                    UpscaledTargetPath: upscaledTargetPath
                );
            }
        }

        ArchiveDecision originalMoveDecision;
        try
        {
            originalMoveDecision = await ArchiveMutationBoundary.MoveFileWithHeldLibraryGateAsync(
                session.Batch,
                fileSystem,
                sourcePath,
                targetPath,
                library.NotUpscaledLibraryPath,
                logger,
                protectedOriginals!,
                chapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: cancellationToken,
                sourceProtection: ArchiveMutationProtectionMode.OwnOriginal,
                targetProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct,
                invalidateProtectedOriginals: true,
                preserveProtectedOriginalsOnVerifiedSuccess: true
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupEmptyTargetDirectory(
                targetDirectory,
                createdTargetDirectory,
                logger,
                libraryRoots,
                session.MarkMutationStarting
            );
            throw;
        }
        catch (Exception ex)
        {
            CleanupEmptyTargetDirectory(
                targetDirectory,
                createdTargetDirectory,
                logger,
                libraryRoots,
                session.MarkMutationStarting
            );
            bool originalMaybeMoved =
                FileOrEntryExists(fileSystem, targetPath)
                && !FileOrEntryExists(fileSystem, sourcePath);
            OriginalArchiveIndex? rollbackOriginals = protectedOriginals;
            if (originalMaybeMoved)
            {
                // The original may have moved but the outcome was not a verified success; the
                // working snapshot no longer describes the file system (the boundary invalidates
                // it on an ambiguous failure). Derive a snapshot for the ambiguous state — or
                // load a fresh complete one — so the rollback can move the archive back under
                // the protected-original protections instead of failing closed.
                rollbackOriginals = await TryDeriveAmbiguousMoveRollbackSnapshotAsync(
                    protectedOriginals,
                    chapter,
                    library,
                    session,
                    sourcePath,
                    targetPath,
                    CancellationToken.None
                );
            }

            var rollback = await RollbackRenameMovesAsync(
                session,
                chapter,
                library,
                sourcePath,
                targetPath,
                upscaledSourcePath,
                upscaledTargetPath,
                rollbackOriginals,
                originalMoved: originalMaybeMoved,
                upscaledMaybeMoved: false,
                targetDirectory,
                createdTargetDirectory,
                libraryRoots,
                CancellationToken.None
            );
            logger.LogError(
                ex,
                "Failed to move original chapter file {SourcePath} to {TargetPath} for chapter {ChapterId}. RolledBack: {RolledBack}, RollbackFailed: {RollbackFailed}.",
                sourcePath,
                targetPath,
                chapter.Id,
                rollback.RolledBack,
                rollback.RollbackFailed
            );
            return new ChapterRenameResult(
                ChapterRenameStatus.OriginalMoveFailed,
                ex.Message,
                OriginalMoved: originalMaybeMoved,
                RolledBack: rollback.RolledBack,
                RollbackFailed: rollback.RollbackFailed,
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        if (originalMoveDecision.Action != ArchiveMutationDecision.Proceed)
        {
            CleanupEmptyTargetDirectory(
                targetDirectory,
                createdTargetDirectory,
                logger,
                libraryRoots,
                session.MarkMutationStarting
            );
            bool originalMaybeMoved =
                originalMoveDecision.Action == ArchiveMutationDecision.Preserve
                && FileOrEntryExists(fileSystem, targetPath)
                && !FileOrEntryExists(fileSystem, sourcePath);
            OriginalArchiveIndex? rollbackOriginals = protectedOriginals;
            if (originalMaybeMoved)
            {
                // The preserved outcome was ambiguous: the original may sit at the target while
                // the working snapshot no longer describes the file system. Derive a snapshot for
                // the ambiguous state (or load a fresh complete one) so the rollback can move the
                // archive back instead of failing closed on the invalidated working snapshot.
                rollbackOriginals = await TryDeriveAmbiguousMoveRollbackSnapshotAsync(
                    protectedOriginals,
                    chapter,
                    library,
                    session,
                    sourcePath,
                    targetPath,
                    CancellationToken.None
                );
            }

            var rollback = await RollbackRenameMovesAsync(
                session,
                chapter,
                library,
                sourcePath,
                targetPath,
                upscaledSourcePath,
                upscaledTargetPath,
                rollbackOriginals,
                originalMoved: originalMaybeMoved,
                upscaledMaybeMoved: false,
                targetDirectory,
                createdTargetDirectory,
                libraryRoots,
                CancellationToken.None
            );
            logger.LogError(
                "Refusing to rename chapter {ChapterId} file {SourcePath} to {TargetPath}: {Reason}. The original archive was preserved.",
                chapter.Id,
                sourcePath,
                targetPath,
                originalMoveDecision.Reason
            );
            ChapterRenameStatus failureStatus =
                originalMoveDecision.Action == ArchiveMutationDecision.Refuse
                    ? ChapterRenameStatus.Refused
                    : ChapterRenameStatus.OriginalMoveFailed;
            return new ChapterRenameResult(
                failureStatus,
                originalMoveDecision.Reason,
                OriginalMoved: originalMaybeMoved,
                RolledBack: rollback.RolledBack,
                RollbackFailed: rollback.RollbackFailed,
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        bool originalMoved = true;
        OriginalArchiveIndex? movedProtectedOriginals = ApplyProtectedOriginalDelta(
            protectedOriginals,
            chapter.Id,
            sourcePath,
            targetPath
        );
        protectedOriginals = movedProtectedOriginals;
        if (movedProtectedOriginals is null)
        {
            logger.LogError(
                "Moved original chapter file {SourcePath} to {TargetPath} for chapter {ChapterId}, but the protected original archive snapshot could not be updated; failing closed.",
                sourcePath,
                targetPath,
                chapter.Id
            );
            var rollback = await RollbackRenameMovesAsync(
                session,
                chapter,
                library,
                sourcePath,
                targetPath,
                upscaledSourcePath,
                upscaledTargetPath,
                protectedOriginals,
                originalMoved: true,
                upscaledMaybeMoved: false,
                targetDirectory,
                createdTargetDirectory,
                libraryRoots,
                CancellationToken.None
            );
            return new ChapterRenameResult(
                ChapterRenameStatus.OriginalMoveFailed,
                "the protected original archive snapshot could not be updated after the original move",
                OriginalMoved: true,
                RolledBack: rollback.RolledBack,
                RollbackFailed: rollback.RollbackFailed,
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        // Everything after the verified original move runs under one handler: a cancellation or
        // an unexpected failure must roll the moved archives back, and schedule integrity
        // recovery when the rollback cannot restore them, before it escapes, wherever inside
        // the owned-title load, the upscaled move or the row save it originates.
        bool upscaledMoved = false;
        bool rowSavePhase = false;
        // The upscaled move outcome is known once the move helper confirmed it; otherwise the
        // file system decides: the archive moved when the target holds it and the source no
        // longer does.
        bool ResolveUpscaledMaybeMoved() =>
            upscaledMoved
            || (
                chapter.IsUpscaled
                && upscaledSourcePath is not null
                && upscaledTargetPath is not null
                && FileOrEntryExists(fileSystem, upscaledTargetPath)
                && !FileOrEntryExists(fileSystem, upscaledSourcePath)
            );
        try
        {
            if (chapter.IsUpscaled)
            {
                IReadOnlyCollection<string> ownedSeriesTitles =
                    await LoadOwnedSeriesTitlesFreshAsync(
                        manga,
                        expectedRowMangaId,
                        logger,
                        cancellationToken,
                        mangaTitle
                    );
                // The upscaled helper invalidates the snapshot it is handed on any failed or ambiguous
                // reconciliation. Hand it an independent delta-derived instance with the same entries
                // so a clean upscaled failure (no original entry changed) cannot invalidate the working
                // snapshot the original rollback needs; a real version change is still detected by the
                // boundary's snapshot validation.
                OriginalArchiveIndex? upscaledOriginals = TryDeriveIndependentSnapshot(
                    protectedOriginals,
                    chapter.Id,
                    targetPath
                );
                UpscaledFileReconciliationResult? upscaledMoveResult = null;
                string? upscaledFailureReason = upscaledOriginals is null
                    ? "the protected original archive snapshot could not be prepared for upscaled reconciliation"
                    : null;
                try
                {
                    if (upscaledOriginals is not null)
                    {
                        upscaledMoveResult =
                            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                                fileSystem,
                                metadataHandling,
                                logger,
                                chapter,
                                upscaledSourcePath!,
                                upscaledTargetPath!,
                                mangaTitle,
                                cancellationToken,
                                ownedSeriesTitles,
                                upscaledOriginals,
                                heldLibraryBatch: session.Batch,
                                freshOriginalsLoader: null,
                                preserveProtectedOriginalsOnVerifiedSuccess: true
                            );
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The outer post-move handler below rolls the moved archives back and lets
                    // the cancellation propagate; no separate rollback or recovery runs here.
                    throw;
                }
                catch (Exception ex)
                {
                    upscaledFailureReason = ex.Message;
                    logger.LogError(
                        ex,
                        "Failed to move upscaled chapter archive {UpscaledSource} to {UpscaledTarget} for chapter {ChapterId}.",
                        upscaledSourcePath,
                        upscaledTargetPath,
                        chapter.Id
                    );
                }

                bool upscaledHandled =
                    upscaledMoveResult is not null
                    && upscaledMoveResult.IsSatisfied
                    && !string.IsNullOrWhiteSpace(upscaledMoveResult.FinalPath)
                    && ArchiveFileSafety.PathsAreExactlyEqual(
                        upscaledMoveResult.FinalPath,
                        upscaledTargetPath!
                    );
                if (!upscaledHandled)
                {
                    string reason = upscaledFailureReason
                        ?? upscaledMoveResult?.Reason
                        ?? "the upscaled archive could not be reconciled to the target path";
                    if (upscaledMoveResult?.Reason is not null)
                    {
                        logger.LogWarning(
                            "Upscaled chapter {ChapterId} at {SourcePath} was not reconciled to {TargetPath}: {Reason}",
                            chapter.Id,
                            upscaledSourcePath,
                            upscaledTargetPath,
                            upscaledMoveResult.Reason
                        );
                    }

                    bool upscaledMayHaveMoved =
                        upscaledTargetPath is not null
                        && FileOrEntryExists(fileSystem, upscaledTargetPath)
                        && !FileOrEntryExists(fileSystem, upscaledSourcePath!);
                    var rollback = await RollbackRenameMovesAsync(
                        session,
                        chapter,
                        library,
                        sourcePath,
                        targetPath,
                        upscaledSourcePath,
                        upscaledTargetPath,
                        protectedOriginals,
                        originalMoved: originalMoved,
                        upscaledMaybeMoved: upscaledMayHaveMoved,
                        targetDirectory,
                        createdTargetDirectory,
                        libraryRoots,
                        CancellationToken.None
                    );
                    return new ChapterRenameResult(
                        ChapterRenameStatus.UpscaledMoveFailed,
                        reason,
                        OriginalMoved: originalMoved,
                        UpscaledMoved: upscaledMayHaveMoved,
                        RolledBack: rollback.RolledBack,
                        RollbackFailed: rollback.RollbackFailed,
                        UpscaledRolledBack: rollback.UpscaledRolledBack,
                        UpscaledRollbackFailed: rollback.UpscaledRollbackFailed,
                        OriginalPath: sourcePath,
                        TargetPath: targetPath,
                        UpscaledOriginalPath: upscaledSourcePath,
                        UpscaledTargetPath: upscaledTargetPath
                    );
                }

                upscaledMoved = true;
            }

            rowSavePhase = true;
            var renameChapterEntry = dbContext.Entry(chapter);
            if (!IsTrackedExistingState(renameChapterEntry.State))
            {
                throw new InvalidOperationException(
                    $"the chapter {chapter.Id} is tracked in state {renameChapterEntry.State}, so the rename cannot persist an update to an existing row"
                );
            }

            await using (ApplicationDbContext writeContext = CreateFreshDbContext())
            {
                Chapter? persisted = await writeContext.Chapters.FirstOrDefaultAsync(
                    c => c.Id == chapter.Id,
                    cancellationToken
                );
                if (
                    persisted is null
                    || persisted.MangaId != expectedRowMangaId
                    || !string.Equals(
                        persisted.RelativePath,
                        oldRelativePath,
                        StringComparison.Ordinal
                    )
                    || !string.Equals(persisted.FileName, oldFileName, StringComparison.Ordinal)
                    || persisted.IsUpscaled != expectedRowIsUpscaled
                    || persisted.UpscalerProfileId != expectedRowUpscalerProfileId
                )
                {
                    throw new InvalidOperationException(
                        $"the persisted chapter row {chapter.Id} changed before the rename could be saved"
                    );
                }

                persisted.RelativePath = targetRelativePath;
                persisted.FileName = newFileName;
                var persistedEntry = writeContext.Entry(persisted);
                persistedEntry.Property(c => c.RelativePath).IsModified = true;
                persistedEntry.Property(c => c.FileName).IsModified = true;

                int affectedRows = await writeContext.SaveChangesAsync(cancellationToken);
                bool rowUpdateConfirmed =
                    affectedRows > 0
                    && persistedEntry.State == EntityState.Unchanged
                    && string.Equals(
                        persistedEntry.Property(c => c.RelativePath).OriginalValue,
                        targetRelativePath,
                        StringComparison.Ordinal
                    )
                    && string.Equals(
                        persistedEntry.Property(c => c.FileName).OriginalValue,
                        newFileName,
                        StringComparison.Ordinal
                    );
                if (!rowUpdateConfirmed)
                {
                    throw new InvalidOperationException(
                        $"the renamed chapter row {chapter.Id} update could not be confirmed (affected rows: {affectedRows}, entry state: {persistedEntry.State})"
                    );
                }

                chapter.RelativePath = targetRelativePath;
                chapter.FileName = newFileName;
                chapter.ModifiedAt = persisted.ModifiedAt;
                session.MarkMutationStarting();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The row save may have assigned the new path/name before it cancelled; restoring
            // the old values keeps the tracked graph aligned with the rolled-back files (a no-op
            // when the cancellation escaped before the row save ran).
            chapter.RelativePath = oldRelativePath;
            chapter.FileName = oldFileName;
            bool upscaledMaybeMoved = ResolveUpscaledMaybeMoved();
            (
                bool rolledBack,
                bool rollbackFailed,
                bool upscaledRolledBack,
                bool upscaledRollbackFailed
            ) rollback = await RollbackRenameMovesAsync(
                session,
                chapter,
                library,
                sourcePath,
                targetPath,
                upscaledSourcePath,
                upscaledTargetPath,
                protectedOriginals,
                originalMoved: originalMoved,
                upscaledMaybeMoved: upscaledMaybeMoved,
                targetDirectory,
                createdTargetDirectory,
                libraryRoots,
                CancellationToken.None
            );
            bool recoveryNeeded =
                rollback.rollbackFailed
                || rollback.upscaledRollbackFailed
                || (originalMoved && !rollback.rolledBack)
                || (upscaledMaybeMoved && !rollback.upscaledRolledBack);
            if (recoveryNeeded)
            {
                logger.LogError(
                    "Cancelled rename of chapter {ChapterId} could not roll back every moved archive. RolledBack: {RolledBack}, RollbackFailed: {RollbackFailed}, UpscaledRolledBack: {UpscaledRolledBack}, UpscaledRollbackFailed: {UpscaledRollbackFailed}.",
                    chapter.Id,
                    rollback.rolledBack,
                    rollback.rollbackFailed,
                    rollback.upscaledRolledBack,
                    rollback.upscaledRollbackFailed
                );
                // The cancellation escapes before RenameChapterFileAsync's result-based
                // recovery decision can run, so schedule integrity recovery here whenever
                // the rollback did not fully restore a moved archive. Best-effort and
                // deduplicated by the scheduler; the cancellation itself still propagates.
                await TryEnqueueIntegrityRecoveryAsync(library);
            }

            throw;
        }
        catch (Exception ex)
        {
            // The row save may have assigned the new path/name before it failed; restoring the
            // old values keeps the tracked graph aligned with the rolled-back files (a no-op
            // when the failure escaped before the row save ran).
            chapter.RelativePath = oldRelativePath;
            chapter.FileName = oldFileName;
            bool upscaledMaybeMoved = ResolveUpscaledMaybeMoved();
            var rollback = await RollbackRenameMovesAsync(
                session,
                chapter,
                library,
                sourcePath,
                targetPath,
                upscaledSourcePath,
                upscaledTargetPath,
                protectedOriginals,
                originalMoved: originalMoved,
                upscaledMaybeMoved: upscaledMaybeMoved,
                targetDirectory,
                createdTargetDirectory,
                libraryRoots,
                CancellationToken.None
            );
            if (rowSavePhase)
            {
                logger.LogError(
                    ex,
                    "Failed to persist renamed chapter {ChapterId} path '{RelativePath}'. RolledBack: {RolledBack}, RollbackFailed: {RollbackFailed}, UpscaledRolledBack: {UpscaledRolledBack}, UpscaledRollbackFailed: {UpscaledRollbackFailed}.",
                    chapter.Id,
                    targetRelativePath,
                    rollback.RolledBack,
                    rollback.RollbackFailed,
                    rollback.UpscaledRolledBack,
                    rollback.UpscaledRollbackFailed
                );
            }
            else
            {
                logger.LogError(
                    ex,
                    "Failed to finish renaming chapter {ChapterId} after the original move. RolledBack: {RolledBack}, RollbackFailed: {RollbackFailed}, UpscaledRolledBack: {UpscaledRolledBack}, UpscaledRollbackFailed: {UpscaledRollbackFailed}.",
                    chapter.Id,
                    rollback.RolledBack,
                    rollback.RollbackFailed,
                    rollback.UpscaledRolledBack,
                    rollback.UpscaledRollbackFailed
                );
            }

            // A returned failure lets RenameChapterFileAsync's result-based recovery decision
            // enqueue integrity recovery exactly once when the rollback left a moved archive
            // unrestored; the cancellation path above enqueues directly because it rethrows.
            return new ChapterRenameResult(
                rowSavePhase ? ChapterRenameStatus.Failed : ChapterRenameStatus.OriginalMoveFailed,
                ex.Message,
                OriginalMoved: originalMoved,
                UpscaledMoved: upscaledMaybeMoved,
                RolledBack: rollback.RolledBack,
                RollbackFailed: rollback.RollbackFailed,
                UpscaledRolledBack: rollback.UpscaledRolledBack,
                UpscaledRollbackFailed: rollback.UpscaledRollbackFailed,
                OriginalPath: sourcePath,
                TargetPath: targetPath,
                UpscaledOriginalPath: upscaledSourcePath,
                UpscaledTargetPath: upscaledTargetPath
            );
        }

        string? sourceDirectory = Path.GetDirectoryName(sourcePath);
        if (sourceDirectory is not null)
        {
            // Walk upward only from the directory this chapter's move emptied so nested relative
            // paths do not leave empty parent directories behind; library roots stay protected.
            EmptyDirectoryCleanup.DeleteEmptyParents(
                sourceDirectory,
                logger,
                libraryRoots,
                session.MarkMutationStarting
            );
        }

        if (chapter.IsUpscaled && upscaledSourcePath is not null)
        {
            string? upscaledSourceDirectory = Path.GetDirectoryName(upscaledSourcePath);
            if (
                upscaledSourceDirectory is not null
                && (
                    sourceDirectory is null
                    || !ArchiveFileSafety.PathsAreExactlyEqual(
                        upscaledSourceDirectory,
                        sourceDirectory
                    )
                )
            )
            {
                EmptyDirectoryCleanup.DeleteEmptyParents(
                    upscaledSourceDirectory,
                    logger,
                    libraryRoots,
                    session.MarkMutationStarting
                );
            }
        }

        return new ChapterRenameResult(
            ChapterRenameStatus.Succeeded,
            OriginalMoved: originalMoved,
            UpscaledMoved: upscaledMoved,
            RowUpdated: true,
            OriginalPath: sourcePath,
            TargetPath: targetPath,
            UpscaledOriginalPath: upscaledSourcePath,
            UpscaledTargetPath: upscaledTargetPath
        );
    }

    private async Task<(
        bool RolledBack,
        bool RollbackFailed,
        bool UpscaledRolledBack,
        bool UpscaledRollbackFailed
    )> RollbackRenameMovesAsync(
        LibraryMutationSession session,
        Chapter chapter,
        Library library,
        string sourcePath,
        string targetPath,
        string? upscaledSourcePath,
        string? upscaledTargetPath,
        OriginalArchiveIndex? protectedOriginals,
        bool originalMoved,
        bool upscaledMaybeMoved,
        string? targetDirectory,
        bool createdTargetDirectory,
        string[] libraryRoots,
        CancellationToken cancellationToken
    )
    {
        bool upscaledRolledBack = false;
        bool upscaledRollbackFailed = false;
        if (upscaledMaybeMoved)
        {
            if (
                string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
                || string.IsNullOrWhiteSpace(upscaledSourcePath)
                || string.IsNullOrWhiteSpace(upscaledTargetPath)
            )
            {
                upscaledRollbackFailed = true;
                logger.LogError(
                    "Cannot roll back upscaled chapter archive for chapter {ChapterId}: the upscaled root or paths are not configured (source: '{UpscaledSourcePath}', target: '{UpscaledTargetPath}').",
                    chapter.Id,
                    upscaledSourcePath,
                    upscaledTargetPath
                );
            }
            else
            {
                bool upscaledSourceExists = FileOrEntryExists(fileSystem, upscaledSourcePath);
                bool upscaledTargetExists = FileOrEntryExists(fileSystem, upscaledTargetPath);
                if (upscaledSourceExists && !upscaledTargetExists)
                {
                    upscaledRolledBack = true;
                }
                else if (upscaledTargetExists)
                {
                    if (
                        protectedOriginals is null
                        || protectedOriginals.IsStale
                        || !protectedOriginals.IsChapterPathLookupUsable
                    )
                    {
                        upscaledRollbackFailed = true;
                        logger.LogError(
                            "Cannot roll back upscaled chapter archive from {UpscaledTargetPath} to {UpscaledSourcePath} for chapter {ChapterId}: the protected original archive snapshot is not usable. Failing closed without moving the archive.",
                            upscaledTargetPath,
                            upscaledSourcePath,
                            chapter.Id
                        );
                    }
                    else
                    {
                        try
                        {
                            ArchiveDecision upscaledRollbackDecision =
                                await ArchiveMutationBoundary.MoveFileWithHeldLibraryGateAsync(
                                    session.Batch,
                                    fileSystem,
                                    upscaledTargetPath,
                                    upscaledSourcePath,
                                    library.UpscaledLibraryPath,
                                    logger,
                                    protectedOriginals,
                                    chapter.Id,
                                    operationTargetsOwnOriginal: false,
                                    cancellationToken: cancellationToken,
                                    sourceProtection: ArchiveMutationProtectionMode.Distinct,
                                    targetProtection: ArchiveMutationProtectionMode.Distinct,
                                    invalidateProtectedOriginals: true,
                                    preserveProtectedOriginalsOnVerifiedSuccess: true
                                );
                            bool upscaledRollbackConfirmed =
                                upscaledRollbackDecision.Action == ArchiveMutationDecision.Proceed
                                && FileOrEntryExists(fileSystem, upscaledSourcePath)
                                && !FileOrEntryExists(fileSystem, upscaledTargetPath);
                            if (!upscaledRollbackConfirmed)
                            {
                                upscaledRollbackFailed = true;
                                logger.LogError(
                                    "Failed to roll back upscaled chapter archive from {UpscaledTargetPath} to {UpscaledSourcePath} for chapter {ChapterId}: {Reason}",
                                    upscaledTargetPath,
                                    upscaledSourcePath,
                                    chapter.Id,
                                    upscaledRollbackDecision.Action
                                    == ArchiveMutationDecision.Proceed
                                        ? "the destination was not confirmed after the rollback move"
                                        : upscaledRollbackDecision.Reason
                                );
                            }
                            else
                            {
                                upscaledRolledBack = true;
                                string? upscaledTargetDirectory = Path.GetDirectoryName(
                                    upscaledTargetPath
                                );
                                if (upscaledTargetDirectory is not null)
                                {
                                    EmptyDirectoryCleanup.DeleteIfEmpty(
                                        upscaledTargetDirectory,
                                        logger,
                                        libraryRoots,
                                        session.MarkMutationStarting
                                    );
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            upscaledRollbackFailed = true;
                            logger.LogError(
                                ex,
                                "Failed to roll back upscaled chapter archive from {UpscaledTargetPath} to {UpscaledSourcePath} for chapter {ChapterId}.",
                                upscaledTargetPath,
                                upscaledSourcePath,
                                chapter.Id
                            );
                        }
                    }
                }
                else
                {
                    upscaledRollbackFailed = true;
                    logger.LogError(
                        "Cannot roll back upscaled chapter archive for chapter {ChapterId}: neither the moved target {UpscaledTargetPath} nor the source {UpscaledSourcePath} exists.",
                        chapter.Id,
                        upscaledTargetPath,
                        upscaledSourcePath
                    );
                }
            }
        }

        bool rolledBack = false;
        bool rollbackFailed = false;
        if (originalMoved)
        {
            bool sourceExists = FileOrEntryExists(fileSystem, sourcePath);
            bool targetExists = FileOrEntryExists(fileSystem, targetPath);
            if (sourceExists && !targetExists)
            {
                rolledBack = true;
            }
            else if (targetExists)
            {
                if (
                    protectedOriginals is null
                    || protectedOriginals.IsStale
                    || !protectedOriginals.IsChapterPathLookupUsable
                )
                {
                    rollbackFailed = true;
                    logger.LogError(
                        "Cannot roll back original chapter archive from {TargetPath} to {SourcePath} for chapter {ChapterId}: the protected original archive snapshot is not usable. Failing closed without moving the archive.",
                        targetPath,
                        sourcePath,
                        chapter.Id
                    );
                }
                else
                {
                    try
                    {
                        ArchiveDecision rollbackDecision =
                            await ArchiveMutationBoundary.MoveFileWithHeldLibraryGateAsync(
                                session.Batch,
                                fileSystem,
                                targetPath,
                                sourcePath,
                                library.NotUpscaledLibraryPath,
                                logger,
                                protectedOriginals,
                                chapter.Id,
                                operationTargetsOwnOriginal: false,
                                cancellationToken: cancellationToken,
                                sourceProtection: ArchiveMutationProtectionMode.OwnOriginal,
                                targetProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct,
                                invalidateProtectedOriginals: true,
                                preserveProtectedOriginalsOnVerifiedSuccess: true
                            );
                        bool rollbackConfirmed =
                            rollbackDecision.Action == ArchiveMutationDecision.Proceed
                            && FileOrEntryExists(fileSystem, sourcePath)
                            && !FileOrEntryExists(fileSystem, targetPath);
                        if (!rollbackConfirmed)
                        {
                            rollbackFailed = true;
                            logger.LogError(
                                "Failed to roll back original chapter archive from {TargetPath} to {SourcePath} for chapter {ChapterId}: {Reason}",
                                targetPath,
                                sourcePath,
                                chapter.Id,
                                rollbackDecision.Action == ArchiveMutationDecision.Proceed
                                    ? "the destination was not confirmed after the rollback move"
                                    : rollbackDecision.Reason
                            );
                        }
                        else
                        {
                            rolledBack = true;
                            OriginalArchiveIndex? restoredOriginals = ApplyProtectedOriginalDelta(
                                protectedOriginals,
                                chapter.Id,
                                targetPath,
                                sourcePath
                            );
                            if (restoredOriginals is null)
                            {
                                // No further archive operation runs after rollback; leave the
                                // snapshot invalidated so nothing can reuse it.
                                logger.LogError(
                                    "Rolled back original chapter archive from {TargetPath} to {SourcePath} for chapter {ChapterId}, but the protected original archive snapshot could not be updated; the snapshot was left invalid.",
                                    targetPath,
                                    sourcePath,
                                    chapter.Id
                                );
                            }

                            CleanupEmptyTargetDirectory(
                                targetDirectory,
                                createdTargetDirectory,
                                logger,
                                libraryRoots,
                                session.MarkMutationStarting
                            );
                        }
                    }
                    catch (Exception ex)
                    {
                        rollbackFailed = true;
                        logger.LogError(
                            ex,
                            "Failed to roll back original chapter archive from {TargetPath} to {SourcePath} for chapter {ChapterId}.",
                            targetPath,
                            sourcePath,
                            chapter.Id
                        );
                    }
                }
            }
            else
            {
                rollbackFailed = true;
                logger.LogError(
                    "Cannot roll back original chapter archive for chapter {ChapterId}: neither the moved target {TargetPath} nor the source {SourcePath} exists.",
                    chapter.Id,
                    targetPath,
                    sourcePath
                );
            }
        }

        return (rolledBack, rollbackFailed, upscaledRolledBack, upscaledRollbackFailed);
    }

    /// <summary>
    ///     A rename may only update a row that is tracked as an existing persisted entity. Detached,
    ///     Deleted and Added entries are not existing rows: marking properties modified on them
    ///     either throws or deletes the row when the surrounding context is saved.
    /// </summary>
    private static bool IsTrackedExistingState(EntityState state) =>
        state is EntityState.Unchanged or EntityState.Modified;

    private static bool FileOrEntryExists(IFileSystem fileSystem, string path)
    {
        try
        {
            return File.Exists(path) || fileSystem.FileExists(path);
        }
        catch
        {
            return true;
        }
    }

    private static bool EntryExists(IFileSystem fileSystem, string path)
    {
        try
        {
            return ArchiveFileSafety.IsExistingDirectoryEntryOrLink(path)
                || fileSystem.FileExists(path);
        }
        catch
        {
            return true;
        }
    }

    private async Task<bool> TryWriteChapterTitleMetadataAsync(
        LibraryMutationSession mutationSession,
        IReadOnlyCollection<string> libraryRoots,
        Chapter chapter,
        string path,
        string newTitle,
        bool operationTargetsOwnOriginal,
        CancellationToken cancellationToken = default
    )
    {
        OriginalArchiveIndex protectedOriginals = mutationSession.Index;
        ArchiveDecision preDecision = protectedOriginals.Evaluate(
            path,
            chapter.Id,
            operationTargetsOwnOriginal,
            logger
        );
        if (preDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogWarning(
                "Refusing to update chapter {ChapterId} metadata at {ChapterPath}: {Reason}. No metadata was changed.",
                chapter.Id,
                path,
                preDecision.Reason
            );
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync([path], cancellationToken);
        IDisposable? permit = null;
        try
        {
            permit = ArchiveMutationPermit.CreateScope([path]);
            if (!mutationSession.Batch.CoversAll(libraryRoots))
            {
                logger.LogWarning(
                    "Refusing to update chapter {ChapterId} metadata at {ChapterPath}: the held library mutation batch does not cover the library root(s). No metadata was changed.",
                    chapter.Id,
                    path
                );
                return false;
            }

            if (
                !LibraryMutationValidation.TryValidateVersionedSnapshot(
                    protectedOriginals,
                    libraryRoots,
                    mutationSession.Batch,
                    out string? staleReason
                )
            )
            {
                logger.LogWarning(
                    "Refusing to update chapter {ChapterId} metadata at {ChapterPath} after acquiring its gate: {Reason}. No metadata was changed.",
                    chapter.Id,
                    path,
                    staleReason
                );
                return false;
            }

            ArchiveDecision lockedDecision = protectedOriginals.Evaluate(
                path,
                chapter.Id,
                operationTargetsOwnOriginal,
                logger
            );
            if (lockedDecision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogWarning(
                    "Refusing to update chapter {ChapterId} metadata at {ChapterPath} after acquiring its gate: {Reason}. No metadata was changed.",
                    chapter.Id,
                    path,
                    lockedDecision.Reason
                );
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            ExtractedMetadata metadata = await metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
                path
            ) with
            {
                ChapterTitle = newTitle,
            };
            cancellationToken.ThrowIfCancellationRequested();
            mutationSession.MarkMutationStarting();
            await metadataHandling.WriteComicInfoAsync(path, metadata);
            return true;
        }
        finally
        {
            permit?.Dispose();
            gate.Dispose();
        }
    }

    private async Task<bool> TryRestoreChapterRelativePathAsync(
        Chapter chapter,
        string relativePath
    )
    {
        if (string.Equals(chapter.RelativePath, relativePath, StringComparison.Ordinal))
        {
            return true;
        }

        string currentPersistedRelativePath = chapter.RelativePath;
        DateTime currentPersistedModifiedAt = chapter.ModifiedAt;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await using ApplicationDbContext writeContext = CreateFreshDbContext();
                Chapter? persisted = await writeContext.Chapters.FirstOrDefaultAsync(
                    c => c.Id == chapter.Id,
                    CancellationToken.None
                );
                if (persisted is null)
                {
                    throw new InvalidOperationException(
                        $"the chapter row {chapter.Id} no longer exists"
                    );
                }

                if (string.Equals(persisted.RelativePath, relativePath, StringComparison.Ordinal))
                {
                    SyncRestoredChapterRelativePath(
                        chapter,
                        persisted.RelativePath,
                        persisted.ModifiedAt
                    );
                    return true;
                }

                if (
                    !string.Equals(
                        persisted.RelativePath,
                        currentPersistedRelativePath,
                        StringComparison.Ordinal
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"the persisted chapter row {chapter.Id} changed before its relative path could be restored"
                    );
                }

                persisted.RelativePath = relativePath;
                var persistedEntry = writeContext.Entry(persisted);
                persistedEntry.Property(c => c.RelativePath).IsModified = true;
                int affectedRows = await writeContext.SaveChangesAsync(CancellationToken.None);
                bool restored =
                    affectedRows > 0
                    && persistedEntry.State == EntityState.Unchanged
                    && string.Equals(
                        persistedEntry.Property(c => c.RelativePath).OriginalValue,
                        relativePath,
                        StringComparison.Ordinal
                    );
                if (!restored)
                {
                    throw new InvalidOperationException(
                        $"the chapter row {chapter.Id} relative path restore could not be confirmed (affected rows: {affectedRows})"
                    );
                }

                SyncRestoredChapterRelativePath(
                    chapter,
                    persisted.RelativePath,
                    persisted.ModifiedAt
                );
                return true;
            }
            catch (Exception ex)
            {
                if (attempt < 2)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to restore relative path of chapter {ChapterId} to {RelativePath} on attempt {Attempt}; retrying.",
                        chapter.Id,
                        relativePath,
                        attempt
                    );
                }
                else
                {
                    logger.LogError(
                        ex,
                        "Failed to restore relative path of chapter {ChapterId} to {RelativePath} after {Attempts} attempts; the row remains at its canonical path and the preserved original at the old path may be unassociated until manual recovery.",
                        chapter.Id,
                        relativePath,
                        2
                    );
                }
            }
        }

        // Leave the database authoritative: reload the stored row (best effort) and keep the
        // caller's tracked entity clean and consistent with it.
        string authoritativeRelativePath = currentPersistedRelativePath;
        DateTime authoritativeModifiedAt = currentPersistedModifiedAt;
        try
        {
            await using ApplicationDbContext readContext = CreateFreshDbContext();
            Chapter? stored = await readContext
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == chapter.Id, CancellationToken.None);
            if (stored is not null)
            {
                authoritativeRelativePath = stored.RelativePath;
                authoritativeModifiedAt = stored.ModifiedAt;
            }
        }
        catch (Exception readEx)
        {
            logger.LogWarning(
                readEx,
                "Could not reload chapter {ChapterId} after failing to restore its relative path; restoring the last known values on the tracked entity.",
                chapter.Id
            );
        }

        SyncRestoredChapterRelativePath(
            chapter,
            authoritativeRelativePath,
            authoritativeModifiedAt
        );
        return false;
    }

    private void SyncRestoredChapterRelativePath(
        Chapter chapter,
        string relativePath,
        DateTime modifiedAt
    )
    {
        chapter.RelativePath = relativePath;
        chapter.ModifiedAt = modifiedAt;
        MarkTrackedPropertiesClean(
            chapter,
            nameof(Chapter.RelativePath),
            nameof(Chapter.ModifiedAt)
        );
    }

    /// <summary>
    ///     Loads the original-archive index with only its pure CPU-heavy entry build running
    ///     off-circuit (for example off the Blazor circuit) so a large library build does not freeze
    ///     the UI. All EF queries run on the caller's own short-lived fresh context/thread and the
    ///     scoped <see cref="ApplicationDbContext" /> is never touched inside the off-circuit build.
    /// </summary>
    private static Task<OriginalArchiveIndex> LoadOriginalArchiveIndexOffCircuitAsync(
        ApplicationDbContext dbContext,
        Library library,
        CancellationToken cancellationToken
    ) =>
        OriginalArchiveIndex.LoadForLibraryWithOffCircuitBuildAsync(
            dbContext,
            library,
            cancellationToken
        );

    /// <summary>
    ///     Applies one verified chapter move to the working protected-original snapshot in constant
    ///     work: the old path entry is replaced (or the new path added when the old entry is absent).
    ///     Returns null and invalidates the current snapshot when the delta cannot be applied
    ///     (stale/incomplete/unverifiable snapshot or an unresolvable target), so callers fail closed
    ///     instead of rebuilding or reusing a stale snapshot.
    /// </summary>
    private OriginalArchiveIndex? ApplyProtectedOriginalDelta(
        OriginalArchiveIndex? protectedOriginals,
        int chapterId,
        string oldPath,
        string newPath
    )
    {
        BeforeApplyingProtectedOriginalDeltaForTests?.Invoke(protectedOriginals);
        OriginalArchiveIndex? updated = null;
        if (protectedOriginals is not null && protectedOriginals.IsChapterPathLookupUsable)
        {
            updated = protectedOriginals.HasChapterPath(chapterId, oldPath)
                ? protectedOriginals.TryMoveChapterPath(chapterId, oldPath, newPath)
                : protectedOriginals.TryAddChapterPaths(chapterId, [newPath]);
        }

        if (updated is null)
        {
            protectedOriginals?.Invalidate();
            return null;
        }

        OnProtectedOriginalsSnapshotChanged?.Invoke(updated);
        return updated;
    }

    /// <summary>
    ///     Derives an independent snapshot instance with the same verified entries (via a cheap
    ///     same-path delta that reuses resolved paths) so a nested helper that invalidates the
    ///     snapshot it is handed on a failed upscaled reconciliation cannot invalidate the working
    ///     snapshot the caller still needs for rollback.
    /// </summary>
    private static OriginalArchiveIndex? TryDeriveIndependentSnapshot(
        OriginalArchiveIndex? protectedOriginals,
        int chapterId,
        string protectedPath
    )
    {
        if (
            protectedOriginals is null
            || !protectedOriginals.IsChapterPathLookupUsable
            || !protectedOriginals.HasChapterPath(chapterId, protectedPath)
        )
        {
            return null;
        }

        return protectedOriginals.TryMoveChapterPath(chapterId, protectedPath, protectedPath);
    }

    /// <summary>
    ///     Derives a protected-original snapshot for an ambiguous original move whose outcome was
    ///     not a verified success: the chapter's recorded original path is replaced by the target
    ///     path so the rollback can move the archive back under the protected-original protections.
    ///     A usable working snapshot is derived without invalidating it; when it is null or
    ///     unusable (the boundary invalidates it on an ambiguous failure), a fresh complete index
    ///     is loaded under the still-held session gate. Returns null — fail closed — when the gate
    ///     does not cover the library, the fresh index is incomplete/stale, or no entry for the
    ///     recorded source path exists.
    /// </summary>
    private async Task<OriginalArchiveIndex?> TryDeriveAmbiguousMoveRollbackSnapshotAsync(
        OriginalArchiveIndex? protectedOriginals,
        Chapter chapter,
        Library library,
        LibraryMutationSession session,
        string sourcePath,
        string targetPath,
        CancellationToken cancellationToken
    )
    {
        if (
            protectedOriginals is not null
            && protectedOriginals.IsChapterPathLookupUsable
            && protectedOriginals.HasChapterPath(chapter.Id, sourcePath)
        )
        {
            return protectedOriginals.TryMoveChapterPath(chapter.Id, sourcePath, targetPath);
        }

        if (!session.CoversRoot(library.NotUpscaledLibraryPath))
        {
            logger.LogWarning(
                "Cannot derive a rollback snapshot for chapter {ChapterId}: the held library mutation session does not cover library root '{Root}'.",
                chapter.Id,
                library.NotUpscaledLibraryPath
            );
            return null;
        }

        OriginalArchiveIndex? fresh;
        try
        {
            await using ApplicationDbContext rollbackLoadContext = CreateFreshDbContext();
            fresh = await OriginalArchiveIndex.LoadForLibraryAsync(
                rollbackLoadContext,
                library,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            // Never let the rollback-snapshot derivation replace the failure that reached the
            // ambiguous-move catch with a second exception.
            logger.LogWarning(
                ex,
                "Could not load a fresh original archive index to roll back chapter {ChapterId}.",
                chapter.Id
            );
            return null;
        }

        if (fresh is null || !fresh.IsComplete || fresh.IsStale)
        {
            logger.LogWarning(
                "Could not derive a rollback snapshot for chapter {ChapterId}: the fresh original archive index is incomplete or stale.",
                chapter.Id
            );
            return null;
        }

        return fresh.TryMoveChapterPath(chapter.Id, sourcePath, targetPath);
    }

    private static string[] BuildLibraryRoots(Library library)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (
            string? root in new[] { library.NotUpscaledLibraryPath, library.UpscaledLibraryPath }
        )
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized))
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                roots.Add(root);
            }
        }

        return roots.ToArray();
    }

    private static void CleanupEmptyTargetDirectory(
        string? targetDirectory,
        bool created,
        ILogger logger,
        IReadOnlyCollection<string?> protectedLibraryRoots,
        Action markMutation
    )
    {
        if (!created || string.IsNullOrEmpty(targetDirectory))
        {
            return;
        }

        EmptyDirectoryCleanup.DeleteIfEmpty(
            targetDirectory,
            logger,
            protectedLibraryRoots,
            markMutation
        );
    }

    private async Task TryEnqueueIntegrityRecoveryAsync(Library library)
    {
        // Recovery scheduling is best-effort: a failure to resolve the task queue, query persisted
        // tasks or enqueue must never break the rename/reconcile caller that already preserved files.
        try
        {
            await using ApplicationDbContext recoveryQueryContext = CreateFreshDbContext();
            await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                recoveryQueryContext,
                taskQueue,
                library,
                logger
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not enqueue library integrity recovery for library {LibraryId}; preserved files remain for the integrity checker.",
                library?.Id
            );
        }
    }

    internal sealed record UscaledSourceLibrary(Library Library, string Root);

    /// <summary>
    /// Finds the configured library (other than <paramref name="currentLibrary" />) whose upscaled
    /// root strictly contains <paramref name="upscaledPath" />, choosing the most specific matching
    /// root when several are nested. Returns null when no configured library owns the path.
    /// </summary>
    internal static async Task<UscaledSourceLibrary?> TryResolveUpscaledSourceLibraryAsync(
        ApplicationDbContext dbContext,
        Library currentLibrary,
        string upscaledPath,
        CancellationToken cancellationToken = default
    )
    {
        if (dbContext is null || string.IsNullOrWhiteSpace(upscaledPath))
        {
            return null;
        }

        List<Library> candidates = await dbContext
            .Libraries.AsNoTracking()
            .Where(l =>
                l.Id != currentLibrary.Id
                && l.UpscaledLibraryPath != null
                && l.UpscaledLibraryPath != ""
            )
            .ToListAsync(cancellationToken);

        Library? bestLibrary = null;
        string? bestRoot = null;
        string bestNormalizedRoot = string.Empty;
        foreach (Library candidate in candidates)
        {
            string? root = candidate.UpscaledLibraryPath;
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (
                !ArchiveFileSafety.IsStrictlyUnderDirectory(upscaledPath, root)
                && !IsLexicallyUnderDirectory(upscaledPath, root)
            )
            {
                continue;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot))
            {
                continue;
            }

            if (bestLibrary is null || normalizedRoot.Length > bestNormalizedRoot.Length)
            {
                bestLibrary = candidate;
                bestRoot = root;
                bestNormalizedRoot = normalizedRoot;
            }
        }

        return bestLibrary is null || bestRoot is null
            ? null
            : new UscaledSourceLibrary(bestLibrary, bestRoot);
    }

    /// <summary>
    /// Lexical (symlink-unresolved) strict containment check used only to identify which configured
    /// library owns a cross-library source path: a symlink inside a library's upscaled root that
    /// resolves outside it still belongs to that source root for index combination, so the combined
    /// original index refuses it before any mutation.
    /// </summary>
    private static bool IsLexicallyUnderDirectory(string path, string root)
    {
        if (
            !PhysicalPathResolver.TryNormalizeFullPath(path, out string normalizedPath)
            || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
        )
        {
            return false;
        }

        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.Length > prefix.Length
            && normalizedPath.StartsWith(prefix, comparison);
    }

    /// <summary>
    ///     The tracked library-graph state the manga-title transaction mutates, captured before the
    ///     transaction starts so a failed save/commit can restore it in place after the rollback.
    ///     EF does not unwind the change tracker when a transaction rolls back, and the timestamp
    ///     interceptor has already bumped the tracked entities' ModifiedAt by the time the save
    ///     fails.
    /// </summary>
    private sealed record TrackedPropertySnapshot(
        string Name,
        object? CurrentValue,
        object? OriginalValue,
        bool IsModified
    );

    private sealed record TrackedEntitySnapshot(
        object Entity,
        EntityState State,
        IReadOnlyList<TrackedPropertySnapshot> Properties
    );

    private sealed record TitleTransactionGraphSnapshot(
        TrackedEntitySnapshot Manga,
        IReadOnlyList<TrackedAlternativeTitleSnapshot> AlternativeTitles,
        IReadOnlyList<TrackedChapterSnapshot> Chapters
    );

    private sealed record TrackedAlternativeTitleSnapshot(
        MangaAlternativeTitle Title,
        EntityState State
    );

    private sealed record TrackedChapterSnapshot(Chapter Chapter, TrackedEntitySnapshot Snapshot);

    private TrackedEntitySnapshot CaptureTrackedEntitySnapshot(object entity)
    {
        var entry = dbContext.Entry(entity);
        var properties = new List<TrackedPropertySnapshot>();
        if (entry.State != EntityState.Detached)
        {
            foreach (var property in entry.Properties)
            {
                properties.Add(
                    new TrackedPropertySnapshot(
                        property.Metadata.Name,
                        property.CurrentValue,
                        property.OriginalValue,
                        property.IsModified
                    )
                );
            }
        }

        return new TrackedEntitySnapshot(entity, entry.State, properties);
    }

    private TitleTransactionGraphSnapshot CaptureTitleTransactionGraphSnapshot(
        Manga manga,
        IReadOnlyList<ChapterRenameOperation> renameOperations
    ) =>
        new(
            CaptureTrackedEntitySnapshot(manga),
            manga
                .OtherTitles.Select(t => new TrackedAlternativeTitleSnapshot(
                    t,
                    TryGetTrackedEntityState(dbContext, t)
                ))
                .ToList(),
            renameOperations
                .Select(op => new TrackedChapterSnapshot(
                    op.Chapter,
                    CaptureTrackedEntitySnapshot(op.Chapter)
                ))
                .ToList()
        );

    private void TryRestoreTitleTransactionGraph(
        Manga manga,
        TitleTransactionGraphSnapshot snapshot,
        string failureContext
    )
    {
        // Best-effort: a restore failure must never mask the failure that triggered it.
        try
        {
            RestoreTitleTransactionGraph(manga, snapshot);
        }
        catch (Exception restoreEx)
        {
            logger.LogWarning(
                restoreEx,
                "Failed to restore the tracked library graph after {FailureContext} during manga rename; the change tracker may retain uncommitted changes.",
                failureContext
            );
        }
    }

    private void RestoreTitleTransactionGraph(Manga manga, TitleTransactionGraphSnapshot snapshot)
    {
        // Entities ChangePrimaryTitle introduced are not part of the pre-transaction graph:
        // detach them so the tracker does not keep an Added row the rolled-back save never
        // committed.
        foreach (MangaAlternativeTitle current in manga.OtherTitles.ToList())
        {
            if (
                !snapshot.AlternativeTitles.Any(captured =>
                    ReferenceEquals(captured.Title, current)
                )
            )
            {
                TrySetTrackedEntityState(dbContext, current, EntityState.Detached);
            }
        }

        manga.OtherTitles.Clear();
        foreach (TrackedAlternativeTitleSnapshot captured in snapshot.AlternativeTitles)
        {
            manga.OtherTitles.Add(captured.Title);
            TrySetTrackedEntityState(dbContext, captured.Title, captured.State);
        }

        RestoreTrackedEntitySnapshot(manga, snapshot.Manga);

        foreach (TrackedChapterSnapshot captured in snapshot.Chapters)
        {
            RestoreTrackedEntitySnapshot(captured.Chapter, captured.Snapshot);
        }
    }

    private void RestoreTrackedEntitySnapshot(object entity, TrackedEntitySnapshot snapshot)
    {
        var entry = dbContext.Entry(entity);
        if (snapshot.State == EntityState.Detached)
        {
            if (entry.State != EntityState.Detached)
            {
                TrySetTrackedEntityState(dbContext, entity, EntityState.Detached);
            }

            return;
        }

        foreach (TrackedPropertySnapshot property in snapshot.Properties)
        {
            var propertyEntry = entry.Property(property.Name);
            if (!propertyEntry.Metadata.IsKey())
            {
                propertyEntry.CurrentValue = property.CurrentValue;
            }
        }

        if (entry.State != snapshot.State)
        {
            entry.State = snapshot.State;
        }

        foreach (TrackedPropertySnapshot property in snapshot.Properties)
        {
            var propertyEntry = entry.Property(property.Name);
            if (propertyEntry.Metadata.IsKey())
            {
                continue;
            }

            propertyEntry.OriginalValue = property.OriginalValue;
            propertyEntry.CurrentValue = property.CurrentValue;
            propertyEntry.IsModified = property.IsModified;
        }
    }

    private static EntityState TryGetTrackedEntityState(
        ApplicationDbContext dbContext,
        object entity
    )
    {
        try
        {
            return dbContext.Entry(entity).State;
        }
        catch (InvalidOperationException)
        {
            // The entity is not tracked by this context; there is no tracker state to restore.
            return EntityState.Detached;
        }
    }

    private static void TrySetTrackedEntityState(
        ApplicationDbContext dbContext,
        object entity,
        EntityState state
    )
    {
        try
        {
            dbContext.Entry(entity).State = state;
        }
        catch (InvalidOperationException)
        {
            // The entity left the tracker meanwhile; there is nothing to restore.
        }
    }

    private class ChapterRenameOperation
    {
        public required Chapter Chapter { get; set; }
        public required string CurrentPath { get; set; }
        public required string NewPath { get; set; }
        public required string? CurrentUpscaledPath { get; set; }
        public required string? NewUpscaledPath { get; set; }
        public required ExtractedMetadata ExistingMetadata { get; set; }
        public required string CurrentRelativePath { get; set; }
        public required string NewRelativePath { get; set; }
    }

    private async Task<bool> TryRecoverPendingMergeJournalsAsync(
        Library library,
        string operation,
        CancellationToken cancellationToken,
        IEnumerable<Chapter>? chapters = null,
        IEnumerable<string?>? seriesTitles = null
    )
    {
        // Only probe the directories that can hold a journal relevant to this edit; a full
        // recursive journal enumeration per title change would defeat the near-linear rename path.
        if (
            !ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(
                ChapterMergePendingRecovery.BuildRelevantJournalScopes(
                    library,
                    chapters,
                    seriesTitles
                )
            )
        )
        {
            return true;
        }

        ChapterMergePendingRecoverySummary summary;
        await using (ApplicationDbContext recoveryContext = CreateFreshDbContext())
        {
            summary = await ChapterMergePendingRecovery.RecoverLibraryAsync(
                recoveryContext,
                library,
                logger,
                cancellationToken,
                postCommitRecoveryService is null ? null : postCommitRecoveryService.HandleAsync
            );
        }
        if (summary.NeedsAttention)
        {
            logger.LogError(
                "Refusing to {Operation}: pending merge/revert journal recovery needs attention ({Reason}). No files or database rows were changed.",
                operation,
                summary.ConflictReason ?? "unresolved journal conflict"
            );
            return false;
        }

        return true;
    }

    private async Task<List<Chapter>?> LoadFreshChaptersForRenameAsync(
        Manga manga,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext queryContext = CreateFreshDbContext();
        Manga? freshManga = await queryContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == manga.Id, cancellationToken);
        if (freshManga is null)
        {
            return null;
        }

        await ApplyFreshMangaAndLibraryAsync(manga, freshManga, queryContext, cancellationToken);

        var trackedChapters = new Dictionary<int, Chapter>();
        foreach (var entry in dbContext.ChangeTracker.Entries<Chapter>())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Modified)
            {
                trackedChapters[entry.Entity.Id] = entry.Entity;
            }
        }

        var freshChapters = new List<Chapter>(freshManga.Chapters.Count);
        foreach (Chapter fresh in freshManga.Chapters)
        {
            if (!trackedChapters.TryGetValue(fresh.Id, out Chapter? tracked))
            {
                Chapter? local = dbContext
                    .ChangeTracker.Entries<Chapter>()
                    .FirstOrDefault(entry => entry.Entity.Id == fresh.Id)
                    ?.Entity;
                if (local is not null)
                {
                    tracked = local;
                }
                else
                {
                    dbContext.Chapters.Attach(fresh);
                    tracked = fresh;
                }
            }

            string relativePath = fresh.RelativePath;
            bool isUpscaled = fresh.IsUpscaled;
            int? upscalerProfileId = fresh.UpscalerProfileId;
            int mangaId = fresh.MangaId;
            SyncTrackedScalarFromFresh(tracked, nameof(Chapter.FileName), fresh.FileName);
            SyncTrackedScalarFromFresh(tracked, nameof(Chapter.RelativePath), relativePath);
            SyncTrackedScalarFromFresh(tracked, nameof(Chapter.IsUpscaled), isUpscaled);
            SyncTrackedScalarFromFresh(
                tracked,
                nameof(Chapter.UpscalerProfileId),
                upscalerProfileId
            );
            SyncTrackedScalarFromFresh(tracked, nameof(Chapter.MangaId), mangaId);
            tracked.Manga ??= manga;
            freshChapters.Add(tracked);
        }

        return freshChapters;
    }

    private async Task RefreshMangaAndLibraryAsync(Manga manga, CancellationToken cancellationToken)
    {
        bool chaptersLoaded = dbContext.Entry(manga).Collection(m => m.Chapters).IsLoaded;
        await using ApplicationDbContext queryContext = CreateFreshDbContext();
        IQueryable<Manga> query = queryContext.MangaSeries.AsNoTracking().Include(m => m.Library);
        if (!chaptersLoaded)
        {
            query = query.Include(m => m.Chapters);
        }

        Manga? freshManga = await query.FirstOrDefaultAsync(
            m => m.Id == manga.Id,
            cancellationToken
        );
        if (freshManga is not null)
        {
            await ApplyFreshMangaAndLibraryAsync(
                manga,
                freshManga,
                queryContext,
                cancellationToken
            );
            if (!chaptersLoaded)
            {
                var trackedChaptersById = new Dictionary<int, Chapter>();
                foreach (var entry in dbContext.ChangeTracker.Entries<Chapter>())
                {
                    if (entry.State is EntityState.Unchanged or EntityState.Modified)
                    {
                        trackedChaptersById[entry.Entity.Id] = entry.Entity;
                    }
                }

                foreach (Chapter freshChapter in freshManga.Chapters)
                {
                    Chapter tracked;
                    if (!trackedChaptersById.TryGetValue(freshChapter.Id, out Chapter? existing))
                    {
                        Chapter? local = dbContext
                            .ChangeTracker.Entries<Chapter>()
                            .FirstOrDefault(entry => entry.Entity.Id == freshChapter.Id)
                            ?.Entity;
                        if (local is not null)
                        {
                            tracked = local;
                        }
                        else
                        {
                            freshChapter.Manga = manga;
                            dbContext.Chapters.Attach(freshChapter);
                            tracked = freshChapter;
                        }
                    }
                    else
                    {
                        tracked = existing;
                    }

                    tracked.Manga ??= manga;
                    if (!manga.Chapters.Contains(tracked))
                    {
                        manga.Chapters.Add(tracked);
                    }
                }

                dbContext.Entry(manga).Collection(m => m.Chapters).IsLoaded = true;
            }

            if (freshManga.Library is not null)
            {
                dbContext.Entry(manga).Reference(m => m.Library).IsLoaded = true;
            }
        }
    }

    private async Task ApplyFreshMangaAndLibraryAsync(
        Manga manga,
        Manga freshManga,
        ApplicationDbContext freshQueryContext,
        CancellationToken cancellationToken
    )
    {
        SyncTrackedScalarFromFresh(manga, nameof(Manga.PrimaryTitle), freshManga.PrimaryTitle);
        SyncTrackedScalarFromFresh(manga, nameof(Manga.LibraryId), freshManga.LibraryId);
        if (freshManga.Library is null)
        {
            return;
        }

        Library? trackedLibrary = dbContext.Libraries.Local.FirstOrDefault(library =>
            library.Id == freshManga.Library.Id
        );
        trackedLibrary ??= manga.Library?.Id == freshManga.Library.Id ? manga.Library : null;
        if (trackedLibrary is null)
        {
            trackedLibrary = await freshQueryContext
                .Libraries.AsNoTracking()
                .FirstOrDefaultAsync(
                    library => library.Id == freshManga.Library.Id,
                    cancellationToken
                );
            if (trackedLibrary is not null)
            {
                dbContext.Libraries.Attach(trackedLibrary);
            }
        }

        if (trackedLibrary is not null)
        {
            foreach (var property in dbContext.Entry(trackedLibrary).Properties.ToList())
            {
                string propertyName = property.Metadata.Name;
                System.Reflection.PropertyInfo? clrProperty = freshManga
                    .Library.GetType()
                    .GetProperty(propertyName);
                if (clrProperty is null || !clrProperty.CanRead || !clrProperty.CanWrite)
                {
                    continue;
                }

                SyncTrackedScalarFromFresh(
                    trackedLibrary,
                    propertyName,
                    clrProperty.GetValue(freshManga.Library)
                );
            }

            manga.Library = trackedLibrary;
        }
        else
        {
            manga.Library = freshManga.Library;
        }
    }

    /// <summary>
    ///     Synchronises the configured roots of a tracked library from the freshly resolved library
    ///     row without discarding pending edits to unrelated properties.
    /// </summary>
    private void SyncTrackedLibraryRootsFromFresh(Library trackedLibrary, Library freshLibrary)
    {
        SyncTrackedScalarFromFresh(
            trackedLibrary,
            nameof(Library.NotUpscaledLibraryPath),
            freshLibrary.NotUpscaledLibraryPath
        );
        SyncTrackedScalarFromFresh(
            trackedLibrary,
            nameof(Library.UpscaledLibraryPath),
            freshLibrary.UpscaledLibraryPath
        );
    }

    /// <summary>
    ///     Fails closed when a tracked library about to be bound has a pending edit to a configured
    ///     root that differs from the freshly resolved row. Applying the fresh-root path plan while
    ///     the caller graph kept pending roots would make the move helper and the plan disagree, and
    ///     overwriting the pending edit would silently discard the caller's change.
    /// </summary>
    private void EnsureTrackedLibraryRootsHaveNoConflictingPendingEdits(
        Library trackedLibrary,
        Library freshLibrary
    )
    {
        var entry = dbContext.Entry(trackedLibrary);
        if (entry.State == EntityState.Detached)
        {
            return;
        }

        if (entry.State is EntityState.Added or EntityState.Deleted)
        {
            throw new InvalidOperationException(
                $"Refusing to apply a manga title to an upscaled chapter because library {trackedLibrary.Id} is tracked in pending state {entry.State} that conflicts with the freshly resolved library row. No files or metadata were changed."
            );
        }

        foreach (
            (string propertyName, object? freshValue) in new[]
            {
                (nameof(Library.NotUpscaledLibraryPath), freshLibrary.NotUpscaledLibraryPath),
                (nameof(Library.UpscaledLibraryPath), freshLibrary.UpscaledLibraryPath),
            }
        )
        {
            var propertyEntry = entry.Property(propertyName);
            if (propertyEntry.IsModified && !Equals(propertyEntry.CurrentValue, freshValue))
            {
                throw new InvalidOperationException(
                    $"Refusing to apply a manga title to an upscaled chapter because library {trackedLibrary.Id} has a pending edit to {propertyName} that conflicts with the freshly resolved library roots. No files or metadata were changed."
                );
            }
        }
    }

    /// <summary>
    ///     Fails closed when the caller's tracked manga has an unsaved library assignment that
    ///     conflicts with the freshly resolved library row. Silently rebinding would overwrite the
    ///     user's pending edit while the applied path follows the fresh library.
    /// </summary>
    private void EnsureCallerLibraryAssignmentHasNoConflictingPendingEdit(
        Manga callerManga,
        Library trackedCurrentLibrary,
        Library freshLibrary
    )
    {
        // Read the pending scalar/navigation state without letting DetectChanges run relationship
        // fixup: fixup would immediately rewrite the navigation to the pending library (or null when
        // the pending target is untracked), hiding the conflict and corrupting the caller's graph
        // even when this guard refuses.
        bool previousAutoDetect = dbContext.ChangeTracker.AutoDetectChangesEnabled;
        dbContext.ChangeTracker.AutoDetectChangesEnabled = false;
        int originalLibraryId;
        int currentLibraryId;
        try
        {
            var mangaEntry = dbContext.Entry(callerManga);
            if (
                mangaEntry.State is EntityState.Detached or EntityState.Added or EntityState.Deleted
            )
            {
                return;
            }

            var libraryIdProperty = mangaEntry.Property(nameof(Manga.LibraryId));
            originalLibraryId = Convert.ToInt32(libraryIdProperty.OriginalValue);
            currentLibraryId = Convert.ToInt32(libraryIdProperty.CurrentValue);
        }
        finally
        {
            dbContext.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetect;
        }

        bool pendingScalarEdit = currentLibraryId != originalLibraryId;
        bool pendingNavigationEdit =
            trackedCurrentLibrary.Id != originalLibraryId
            && trackedCurrentLibrary.Id != freshLibrary.Id;
        if ((pendingScalarEdit && currentLibraryId != freshLibrary.Id) || pendingNavigationEdit)
        {
            throw new InvalidOperationException(
                $"Refusing to apply a manga title to an upscaled chapter because manga {callerManga.Id} has a pending library assignment that conflicts with the freshly resolved library {freshLibrary.Id}. No files or metadata were changed."
            );
        }
    }

    /// <summary>
    ///     Copies one freshly read scalar value onto a tracked entity and marks only that property
    ///     clean, preserving unrelated pending edits on the caller's entity.
    /// </summary>
    private void SyncTrackedScalarFromFresh(object entity, string propertyName, object? value)
    {
        var entry = dbContext.Entry(entity);
        if (entry.State is EntityState.Added or EntityState.Deleted)
        {
            return;
        }

        System.Reflection.PropertyInfo? clrProperty = entity.GetType().GetProperty(propertyName);
        if (clrProperty is null || !clrProperty.CanWrite)
        {
            return;
        }

        if (entry.State == EntityState.Detached)
        {
            clrProperty.SetValue(entity, value);
            return;
        }

        var propertyEntry = entry.Property(propertyName);
        if (propertyEntry.Metadata.IsKey() || propertyEntry.IsModified)
        {
            return;
        }

        clrProperty.SetValue(entity, value);
        propertyEntry.OriginalValue = value;
        propertyEntry.CurrentValue = value;
        propertyEntry.IsModified = false;
        if (entry.State == EntityState.Modified && !entry.Properties.Any(p => p.IsModified))
        {
            entry.State = EntityState.Unchanged;
        }
    }

    private sealed record ApplyPreflightValue(OriginalArchiveIndex? Index, string? RefusalReason);

    private sealed record ApplyOriginalsPreflight(
        OriginalArchiveIndex? Index,
        Library? CurrentLibrary,
        UscaledSourceLibrary? SourceLibrary,
        string? RefusalReason
    );

    private sealed record ApplyPathPlan(
        string UpscaledLibraryPath,
        string TargetRelativePath,
        string NewChapterPath
    );

    private async Task<ApplyPathPlan> DeriveApplyPathPlanAsync(
        Library library,
        Chapter chapter,
        string newTitle,
        string origChapterPath,
        CancellationToken cancellationToken
    )
    {
        string? upscaledLibraryPath = library.UpscaledLibraryPath;
        if (string.IsNullOrEmpty(upscaledLibraryPath))
        {
            throw new InvalidOperationException(loc["Error_UpscaledLibraryPathNotSet"]);
        }

        string notUpscaledRoot = library.NotUpscaledLibraryPath;
        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            notUpscaledRoot,
            upscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to apply manga title '{newTitle}' to upscaled chapter {chapter.Id}: {rootDecision.Reason}. No files or metadata were changed.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        string canonicalRelativePath = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        bool titleChanged = !string.Equals(
            newTitle,
            chapter.Manga?.PrimaryTitle,
            StringComparison.Ordinal
        );
        string canonicalOriginalPath = Path.Combine(notUpscaledRoot, canonicalRelativePath);
        string legacyOriginalPath = Path.Combine(notUpscaledRoot, chapter.RelativePath);
        bool rowAtCanonical = string.Equals(
            chapter.RelativePath,
            canonicalRelativePath,
            StringComparison.Ordinal
        );
        bool legacyOriginalExists =
            File.Exists(legacyOriginalPath) || fileSystem.FileExists(legacyOriginalPath);
        bool canonicalOriginalExists =
            File.Exists(canonicalOriginalPath) || fileSystem.FileExists(canonicalOriginalPath);
        // A canonical original only makes the canonical row path safe when the row is already there
        // or there is no legacy original, or both originals are byte-identical. When both exist with
        // differing bytes, keep the legacy path so neither original nor archive is overwritten.
        bool originalsCompatible =
            canonicalOriginalExists
            && (
                rowAtCanonical
                || !legacyOriginalExists
                || UpscaledChapterFileHelper.FilesAreByteIdentical(
                    legacyOriginalPath,
                    canonicalOriginalPath
                )
            );
        // A legacy row path is only rebound to the canonical title directory when the title changed,
        // the original already sits there compatibly, or the row is already canonical. Otherwise
        // the archive is reconciled at the row's existing path so the row is never rebound without
        // its original.
        bool useCanonicalRelative = titleChanged || originalsCompatible || rowAtCanonical;
        string targetRelativePath = useCanonicalRelative
            ? canonicalRelativePath
            : chapter.RelativePath;
        string newChapterPath = Path.Combine(upscaledLibraryPath, targetRelativePath);

        bool sourceExists = fileSystem.FileExists(origChapterPath);
        bool targetExists = fileSystem.FileExists(newChapterPath) || File.Exists(newChapterPath);
        if (!sourceExists && !targetExists)
        {
            // Another actor may already have moved the archive to the canonical path; when neither
            // path has it there is nothing to reconcile.
            throw new InvalidOperationException(loc["Error_ChapterFileNotFound"]);
        }

        return new ApplyPathPlan(upscaledLibraryPath, targetRelativePath, newChapterPath);
    }

    private async Task<Library> ResolveFreshApplyCurrentLibraryAsync(
        Chapter chapter,
        Library callerLibrary,
        CancellationToken cancellationToken
    )
    {
        if (chapter.Id == 0)
        {
            return callerLibrary;
        }

        await using ApplicationDbContext resolveContext = CreateFreshDbContext();
        // Resolve the current library through narrow projections so the detached result carries no
        // relationship graph that could conflict when rebound onto the caller's graph, and no query
        // looks like a chapter index projection.
        int freshMangaId = await resolveContext
            .Chapters.AsNoTracking()
            .Where(c => c.Id == chapter.Id)
            .Select(c => c.MangaId)
            .FirstOrDefaultAsync(cancellationToken);
        if (freshMangaId == 0)
        {
            return callerLibrary;
        }

        int? freshLibraryId = await resolveContext
            .MangaSeries.AsNoTracking()
            .Where(m => m.Id == freshMangaId)
            .Select(m => (int?)m.LibraryId)
            .FirstOrDefaultAsync(cancellationToken);
        if (freshLibraryId is null)
        {
            return callerLibrary;
        }

        Library? freshLibrary = await resolveContext
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == freshLibraryId.Value, cancellationToken);
        return freshLibrary ?? callerLibrary;
    }

    private async Task<ApplyOriginalsPreflight> PreflightApplyOriginalsAsync(
        Chapter chapter,
        string origChapterPath,
        CancellationToken cancellationToken
    )
    {
        Library? resolvedCurrent = null;
        UscaledSourceLibrary? resolvedSource = null;
        OriginalArchivePreflightEvaluation<ApplyPreflightValue> evaluation;
        await using (ApplicationDbContext preflightContext = CreateFreshDbContext())
        {
            evaluation = await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                preflightContext,
                async ct =>
                {
                    await using ApplicationDbContext resolveContext = CreateFreshDbContext();
                    Chapter? freshChapter = await resolveContext
                        .Chapters.AsNoTracking()
                        .Include(c => c.Manga)
                            .ThenInclude(m => m!.Library)
                        .FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
                    Library? freshLibrary = freshChapter?.Manga?.Library;
                    if (freshLibrary is null)
                    {
                        return Array.Empty<Library>();
                    }

                    UscaledSourceLibrary? source = null;
                    if (
                        !string.IsNullOrWhiteSpace(freshLibrary.UpscaledLibraryPath)
                        && !ArchiveFileSafety.IsStrictlyUnderDirectory(
                            origChapterPath,
                            freshLibrary.UpscaledLibraryPath
                        )
                    )
                    {
                        source = await TryResolveUpscaledSourceLibraryAsync(
                            resolveContext,
                            freshLibrary,
                            origChapterPath,
                            ct
                        );
                    }

                    resolvedCurrent = freshLibrary;
                    resolvedSource = source;
                    return source is null
                        ? new[] { freshLibrary }
                        : new[] { freshLibrary, source.Library };
                },
                logger,
                (indexes, _) =>
                {
                    Library? current = resolvedCurrent;
                    UscaledSourceLibrary? source = resolvedSource;
                    if (current is null)
                    {
                        return Task.FromResult(
                            new ApplyPreflightValue(
                                null,
                                "the current library could not be resolved"
                            )
                        );
                    }

                    if (!indexes.TryGetValue(current.Id, out OriginalArchiveIndex? currentIndex))
                    {
                        return Task.FromResult(
                            new ApplyPreflightValue(
                                null,
                                "the current library original archive index could not be loaded"
                            )
                        );
                    }

                    if (source is null)
                    {
                        if (!currentIndex.IsComplete)
                        {
                            return Task.FromResult(
                                new ApplyPreflightValue(
                                    null,
                                    $"the original archive index for the current library is incomplete ({currentIndex.FailureReason ?? "unknown"})"
                                )
                            );
                        }

                        return Task.FromResult(new ApplyPreflightValue(currentIndex, null));
                    }

                    if (
                        !indexes.TryGetValue(
                            source.Library.Id,
                            out OriginalArchiveIndex? sourceIndex
                        )
                    )
                    {
                        return Task.FromResult(
                            new ApplyPreflightValue(
                                null,
                                $"the source library {source.Library.Id} original archive index could not be loaded"
                            )
                        );
                    }

                    string?[] combinedRoots = LibraryMutationValidation
                        .ConfiguredRoots(current)
                        .Concat(LibraryMutationValidation.ConfiguredRoots(source.Library))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(
                        currentIndex,
                        sourceIndex,
                        combinedRoots
                    );
                    if (!currentIndex.IsComplete || !sourceIndex.IsComplete || !combined.IsComplete)
                    {
                        return Task.FromResult(
                            new ApplyPreflightValue(
                                null,
                                $"the original archive index for the relocation is incomplete (current: {currentIndex.FailureReason ?? "complete"}, source: {sourceIndex.FailureReason ?? "complete"}, combined: {combined.FailureReason ?? "complete"})"
                            )
                        );
                    }

                    return Task.FromResult(new ApplyPreflightValue(combined, null));
                },
                cancellationToken
            );
        }

        ApplyPreflightValue value = evaluation.Succeeded
            ? evaluation.Value
            : new ApplyPreflightValue(null, evaluation.RefusalReason);
        return new ApplyOriginalsPreflight(
            value.Index,
            resolvedCurrent,
            resolvedSource,
            value.RefusalReason
        );
    }

    private async Task<string?> ValidateApplyUnderHeldGateAsync(
        Chapter chapter,
        int expectedMangaId,
        string expectedRelativePath,
        string expectedFileName,
        bool expectedIsUpscaled,
        int? expectedUpscalerProfileId,
        int expectedLibraryId,
        string[] expectedCurrentRoots,
        UscaledSourceLibrary? expectedSourceLibrary,
        string origChapterPath,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext freshContext = CreateFreshDbContext();
        Chapter? freshChapter = await freshContext
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == chapter.Id, cancellationToken);
        if (freshChapter is null)
        {
            return "the chapter row no longer exists after the library mutation gate was acquired";
        }

        if (
            freshChapter.MangaId != expectedMangaId
            || !string.Equals(
                freshChapter.RelativePath,
                expectedRelativePath,
                StringComparison.Ordinal
            )
            || !string.Equals(freshChapter.FileName, expectedFileName, StringComparison.Ordinal)
        )
        {
            return "the chapter row changed after the library mutation gate was acquired";
        }

        if (
            freshChapter.IsUpscaled != expectedIsUpscaled
            || freshChapter.UpscalerProfileId != expectedUpscalerProfileId
        )
        {
            return "the chapter's upscaled state changed after the library mutation gate was acquired";
        }

        Manga? freshManga = await freshContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.Library)
            .FirstOrDefaultAsync(m => m.Id == freshChapter.MangaId, cancellationToken);
        Library? freshLibrary = freshManga?.Library;
        if (freshManga is null || freshLibrary is null || freshManga.LibraryId != expectedLibraryId)
        {
            return "the chapter's manga or library changed after the library mutation gate was acquired";
        }

        if (!RootSequencesEqual(BuildLibraryRoots(freshLibrary), expectedCurrentRoots))
        {
            return "the current library roots changed after the library mutation gate was acquired";
        }

        UscaledSourceLibrary? freshSource = null;
        if (
            !string.IsNullOrWhiteSpace(freshLibrary.UpscaledLibraryPath)
            && !ArchiveFileSafety.IsStrictlyUnderDirectory(
                origChapterPath,
                freshLibrary.UpscaledLibraryPath
            )
        )
        {
            freshSource = await TryResolveUpscaledSourceLibraryAsync(
                freshContext,
                freshLibrary,
                origChapterPath,
                cancellationToken
            );
        }

        if (expectedSourceLibrary is null)
        {
            if (freshSource is not null)
            {
                return "the source library changed after the library mutation gate was acquired";
            }
        }
        else
        {
            if (
                freshSource is null
                || freshSource.Library.Id != expectedSourceLibrary.Library.Id
                || !ArchiveFileSafety.PathsAreExactlyEqual(
                    freshSource.Root,
                    expectedSourceLibrary.Root
                )
                || !RootSequencesEqual(
                    BuildLibraryRoots(freshSource.Library),
                    BuildLibraryRoots(expectedSourceLibrary.Library)
                )
            )
            {
                return "the source library roots changed after the library mutation gate was acquired";
            }
        }

        return null;
    }

    private async Task<DateTime> PersistAppliedChapterRelativePathAsync(
        Chapter chapter,
        int expectedMangaId,
        string expectedRelativePath,
        string expectedFileName,
        bool expectedIsUpscaled,
        int? expectedUpscalerProfileId,
        string targetRelativePath,
        string[] graphRoots,
        LibraryMutationBatch heldBatch,
        bool publishMutationVersion,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext writeContext = CreateFreshDbContext();
        Chapter? persisted = await writeContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            cancellationToken
        );
        if (
            persisted is null
            || persisted.MangaId != expectedMangaId
            || !string.Equals(
                persisted.RelativePath,
                expectedRelativePath,
                StringComparison.Ordinal
            )
            || !string.Equals(persisted.FileName, expectedFileName, StringComparison.Ordinal)
            || persisted.IsUpscaled != expectedIsUpscaled
            || persisted.UpscalerProfileId != expectedUpscalerProfileId
        )
        {
            throw new InvalidOperationException(
                $"Refusing to update chapter {chapter.Id} relative path because the persisted row changed before the save."
            );
        }

        persisted.RelativePath = targetRelativePath;
        writeContext.Entry(persisted).Property(c => c.RelativePath).IsModified = true;
        await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
            writeContext,
            graphRoots,
            heldBatch,
            ct => writeContext.SaveChangesAsync(ct),
            cancellationToken
        );
        if (publishMutationVersion)
        {
            heldBatch.PublishMutationVersion();
        }

        return persisted.ModifiedAt;
    }

    private static void ValidateTitleTransactionInputs(
        Manga? freshManga,
        IReadOnlyList<Chapter> expectedChapters,
        IReadOnlyList<ChapterRenameOperation> renameOperations,
        string expectedOldTitle,
        int expectedLibraryId,
        string[] expectedLibraryRoots
    )
    {
        if (freshManga is null)
        {
            throw new InvalidOperationException(
                "Refusing the manga title transaction because the manga row no longer exists."
            );
        }

        if (!string.Equals(freshManga.PrimaryTitle, expectedOldTitle, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Refusing the manga title transaction because the stored primary title changed from '{expectedOldTitle}' to '{freshManga.PrimaryTitle}'."
            );
        }

        if (
            freshManga.LibraryId != expectedLibraryId
            || freshManga.Library is null
            || !RootSequencesEqual(BuildLibraryRoots(freshManga.Library), expectedLibraryRoots)
        )
        {
            throw new InvalidOperationException(
                "Refusing the manga title transaction because the manga's library or library roots changed."
            );
        }

        var expectedById = expectedChapters.ToDictionary(c => c.Id);
        if (freshManga.Chapters.Count != expectedById.Count)
        {
            throw new InvalidOperationException(
                "Refusing the manga title transaction because the manga's chapter rows changed."
            );
        }

        foreach (Chapter freshChapter in freshManga.Chapters)
        {
            if (!expectedById.TryGetValue(freshChapter.Id, out Chapter? expected))
            {
                throw new InvalidOperationException(
                    $"Refusing the manga title transaction because chapter {freshChapter.Id} was not part of the planned rename."
                );
            }

            if (
                freshChapter.MangaId != freshManga.Id
                || freshChapter.MangaId != expected.MangaId
                || !string.Equals(
                    freshChapter.RelativePath,
                    expected.RelativePath,
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    freshChapter.FileName,
                    expected.FileName,
                    StringComparison.Ordinal
                )
                || freshChapter.IsUpscaled != expected.IsUpscaled
                || freshChapter.UpscalerProfileId != expected.UpscalerProfileId
            )
            {
                throw new InvalidOperationException(
                    $"Refusing the manga title transaction because chapter {freshChapter.Id} changed."
                );
            }
        }

        foreach (ChapterRenameOperation operation in renameOperations)
        {
            if (!expectedById.ContainsKey(operation.Chapter.Id))
            {
                throw new InvalidOperationException(
                    $"Refusing the manga title transaction because planned chapter {operation.Chapter.Id} is missing."
                );
            }
        }
    }

    private bool ApplyCommittedTitleGraphToTrackedGraph(
        Manga manga,
        Manga freshManga,
        IReadOnlyList<ChapterRenameOperation> renameOperations,
        IReadOnlyList<Chapter> expectedChapters
    )
    {
        try
        {
            ReconcileCommittedAlternativeTitles(manga, freshManga);

            manga.PrimaryTitle = freshManga.PrimaryTitle;
            manga.ModifiedAt = freshManga.ModifiedAt;
            MarkTrackedPropertiesClean(manga, nameof(Manga.PrimaryTitle), nameof(Manga.ModifiedAt));

            var committedChaptersById = freshManga.Chapters.ToDictionary(c => c.Id);
            var operationChapterIds = new HashSet<int>();
            foreach (ChapterRenameOperation operation in renameOperations)
            {
                operationChapterIds.Add(operation.Chapter.Id);
                Chapter committedChapter = committedChaptersById[operation.Chapter.Id];
                SyncCommittedChapterScalars(operation.Chapter, committedChapter);
            }

            foreach (Chapter chapter in expectedChapters)
            {
                if (!operationChapterIds.Contains(chapter.Id))
                {
                    Chapter committedChapter = committedChaptersById[chapter.Id];
                    SyncCommittedChapterScalars(chapter, committedChapter);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to map the committed manga title graph for manga {MangaId} onto the tracked graph; continuing with file reconciliation and integrity recovery.",
                manga.Id
            );
            return false;
        }
    }

    private void SyncCommittedChapterScalars(Chapter chapter, Chapter committedChapter)
    {
        // The title transaction commits only the chapter's relative path (and its timestamp).
        // Other chapter columns were not written by this operation, so pending caller edits on
        // them must not be overwritten or marked clean.
        SyncTrackedScalarFromFresh(
            chapter,
            nameof(Chapter.RelativePath),
            committedChapter.RelativePath
        );
        SyncTrackedScalarFromFresh(
            chapter,
            nameof(Chapter.ModifiedAt),
            committedChapter.ModifiedAt
        );
    }

    private void ReconcileCommittedAlternativeTitles(Manga manga, Manga freshManga)
    {
        int mangaId = freshManga.Id;
        var committedTitles = new Dictionary<string, MangaAlternativeTitle>(StringComparer.Ordinal);
        foreach (MangaAlternativeTitle committedTitle in freshManga.OtherTitles)
        {
            committedTitles[committedTitle.Title] = committedTitle;
        }

        List<MangaAlternativeTitle> callerTitles = manga.OtherTitles.ToList();
        var trackedEntries = dbContext
            .ChangeTracker.Entries<MangaAlternativeTitle>()
            .Where(entry =>
                entry.Entity.MangaId == mangaId
                || ReferenceEquals(entry.Entity.Manga, manga)
                || callerTitles.Contains(entry.Entity)
            )
            .ToList();

        var mapped = new List<MangaAlternativeTitle>();
        foreach (MangaAlternativeTitle committedTitle in committedTitles.Values)
        {
            MangaAlternativeTitle? instance = callerTitles.FirstOrDefault(candidate =>
                string.Equals(candidate.Title, committedTitle.Title, StringComparison.Ordinal)
                && !IsTrackedDeleted(candidate)
                && (
                    candidate.MangaId == mangaId
                    || candidate.MangaId == 0
                    || ReferenceEquals(candidate.Manga, manga)
                )
            );
            instance ??= trackedEntries
                .Where(entry =>
                    entry.State
                        is EntityState.Unchanged
                            or EntityState.Modified
                            or EntityState.Added
                    && string.Equals(
                        entry.Entity.Title,
                        committedTitle.Title,
                        StringComparison.Ordinal
                    )
                    && (
                        entry.Entity.MangaId == mangaId
                        || entry.Entity.MangaId == 0
                        || ReferenceEquals(entry.Entity.Manga, manga)
                    )
                )
                .Select(entry => entry.Entity)
                .FirstOrDefault();

            // A tracked Deleted (or duplicate same-key) row for the same title would collide with
            // the committed row's (MangaId, Title) key when it is attached/handled.
            foreach (
                var conflicting in trackedEntries.Where(entry =>
                    !ReferenceEquals(entry.Entity, instance)
                    && (
                        (
                            string.Equals(
                                entry.Entity.Title,
                                committedTitle.Title,
                                StringComparison.Ordinal
                            )
                            && (
                                entry.Entity.MangaId == mangaId
                                || entry.Entity.MangaId == 0
                                || ReferenceEquals(entry.Entity.Manga, manga)
                            )
                        )
                        || (
                            entry.State == EntityState.Deleted
                            && string.Equals(
                                entry.Entity.Title,
                                committedTitle.Title,
                                StringComparison.Ordinal
                            )
                        )
                    )
                )
            )
            {
                TrySetTrackedEntityState(dbContext, conflicting.Entity, EntityState.Detached);
            }

            if (instance is null)
            {
                instance = new MangaAlternativeTitle
                {
                    Title = committedTitle.Title,
                    MangaId = mangaId,
                    Manga = manga,
                    CreatedAt = committedTitle.CreatedAt,
                };
                dbContext.MangaAlternativeTitles.Attach(instance);
            }
            else
            {
                instance.Title = committedTitle.Title;
                instance.MangaId = mangaId;
                instance.Manga = manga;
                instance.CreatedAt = committedTitle.CreatedAt;
                var entry = dbContext.Entry(instance);
                if (entry.State == EntityState.Detached)
                {
                    dbContext.MangaAlternativeTitles.Attach(instance);
                }
                else if (entry.State == EntityState.Added)
                {
                    entry.State = EntityState.Unchanged;
                }
            }

            var instanceEntry = dbContext.Entry(instance);
            if (instanceEntry.State != EntityState.Unchanged)
            {
                instanceEntry.State = EntityState.Unchanged;
            }

            MarkTrackedPropertiesClean(
                instance,
                nameof(MangaAlternativeTitle.Title),
                nameof(MangaAlternativeTitle.MangaId),
                nameof(MangaAlternativeTitle.CreatedAt)
            );
            mapped.Add(instance);
        }

        var finalTitles = new List<MangaAlternativeTitle>();
        foreach (MangaAlternativeTitle existing in callerTitles)
        {
            if (mapped.Contains(existing))
            {
                if (!finalTitles.Contains(existing))
                {
                    finalTitles.Add(existing);
                }

                continue;
            }

            if (committedTitles.ContainsKey(existing.Title))
            {
                // A conflicting tracked row for a committed title that could not represent it.
                TrySetTrackedEntityState(dbContext, existing, EntityState.Detached);
                continue;
            }

            EntityState state = TryGetTrackedEntityState(dbContext, existing);
            if (state is EntityState.Unchanged or EntityState.Modified or EntityState.Deleted)
            {
                // An existing persisted row removed from the committed graph: detach it so it is
                // not saved as a stale deletion. Pending Added/Detached drafts are preserved.
                TrySetTrackedEntityState(dbContext, existing, EntityState.Detached);
                continue;
            }

            if (!finalTitles.Contains(existing))
            {
                finalTitles.Add(existing);
            }
        }

        // Tracked existing rows of this manga that are no longer in the committed graph and are not
        // in the caller navigation list (for example a pending deletion) must not linger.
        foreach (var entry in trackedEntries)
        {
            if (mapped.Contains(entry.Entity))
            {
                continue;
            }

            if (entry.State == EntityState.Detached || entry.State == EntityState.Added)
            {
                continue;
            }

            if (committedTitles.ContainsKey(entry.Entity.Title))
            {
                continue;
            }

            if (entry.Entity.MangaId == mangaId || ReferenceEquals(entry.Entity.Manga, manga))
            {
                TrySetTrackedEntityState(dbContext, entry.Entity, EntityState.Detached);
            }
        }

        foreach (MangaAlternativeTitle title in mapped)
        {
            if (!finalTitles.Contains(title))
            {
                finalTitles.Add(title);
            }
        }

        manga.OtherTitles.Clear();
        manga.OtherTitles.AddRange(finalTitles);
    }

    private bool IsTrackedDeleted(MangaAlternativeTitle title)
    {
        try
        {
            return dbContext.Entry(title).State == EntityState.Deleted;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<OriginalArchiveIndex> LoadFreshOriginalArchiveIndexAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext freshContext = CreateFreshDbContext();
        return await LoadOriginalArchiveIndexOffCircuitAsync(
            freshContext,
            library,
            cancellationToken
        );
    }

    private async Task<OriginalArchiveIndex> LoadFreshCombinedOriginalsAsync(
        Library currentLibrary,
        UscaledSourceLibrary? sourceLibrary,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext freshContext = CreateFreshDbContext();
        OriginalArchiveIndex currentOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
            freshContext,
            currentLibrary,
            cancellationToken
        );
        if (sourceLibrary is null)
        {
            return currentOriginals;
        }

        OriginalArchiveIndex sourceOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
            freshContext,
            sourceLibrary.Library,
            cancellationToken
        );
        string?[] combinedRoots = LibraryMutationValidation
            .ConfiguredRoots(currentLibrary)
            .Concat(LibraryMutationValidation.ConfiguredRoots(sourceLibrary.Library))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return OriginalArchiveIndex.Combine(currentOriginals, sourceOriginals, combinedRoots);
    }

    private async Task<IReadOnlyCollection<string>> LoadOwnedSeriesTitlesFreshAsync(
        Manga? manga,
        int mangaId,
        ILogger logger,
        CancellationToken cancellationToken,
        string? expectedTitle = null
    )
    {
        await using ApplicationDbContext freshContext = CreateFreshDbContext();
        if (manga is null)
        {
            return expectedTitle is null ? [] : [expectedTitle];
        }

        return await MangaOwnership.LoadOwnedSeriesTitlesAsync(
            freshContext,
            manga,
            logger,
            cancellationToken,
            expectedTitle
        );
    }

    private static bool RootSequencesEqual(IEnumerable<string> left, IEnumerable<string> right) =>
        LibraryRootSet
            .Create(left.Cast<string?>())
            .Equals(LibraryRootSet.Create(right.Cast<string?>()));

    private sealed record RenamePropertySnapshot(
        string Name,
        object? CurrentValue,
        object? OriginalValue,
        bool IsModified
    );

    private sealed record RenameEntitySnapshot(
        object Entity,
        EntityState State,
        IReadOnlyList<RenamePropertySnapshot> Properties
    );

    private sealed record RenameCallerGraphSnapshot(
        RenameEntitySnapshot Manga,
        RenameEntitySnapshot Chapter
    );

    private sealed record RenameTrackedGraphState(
        EntityState ChapterState,
        Manga? Manga,
        EntityState? MangaState,
        Library? Library,
        EntityState? LibraryState
    );

    private RenameTrackedGraphState ReadRenameTrackedGraphState(Chapter chapter)
    {
        // Entry(entity) may run DetectChanges, which would attach a detached navigation the caller
        // assigned to a tracked chapter. Read states synchronously with auto-detect temporarily off
        // and always restore the caller's setting before any await.
        bool previousAutoDetect = dbContext.ChangeTracker.AutoDetectChangesEnabled;
        dbContext.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            var chapterEntry = dbContext.Entry(chapter);
            Manga? manga = chapter.Manga;
            EntityState? mangaState = manga is null ? null : dbContext.Entry(manga).State;
            Library? library = manga?.Library;
            EntityState? libraryState = library is null ? null : dbContext.Entry(library).State;
            return new RenameTrackedGraphState(
                chapterEntry.State,
                manga,
                mangaState,
                library,
                libraryState
            );
        }
        finally
        {
            dbContext.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetect;
        }
    }

    private RenameCallerGraphSnapshot CaptureRenameCallerGraphSnapshot(
        Manga manga,
        Chapter chapter
    ) =>
        new(
            CaptureRenameEntitySnapshot(
                manga,
                nameof(Manga.PrimaryTitle),
                nameof(Manga.ModifiedAt)
            ),
            CaptureRenameEntitySnapshot(
                chapter,
                nameof(Chapter.FileName),
                nameof(Chapter.RelativePath),
                nameof(Chapter.IsUpscaled),
                nameof(Chapter.UpscalerProfileId),
                nameof(Chapter.ModifiedAt)
            )
        );

    private RenameEntitySnapshot CaptureRenameEntitySnapshot(
        object entity,
        params string[] propertyNames
    )
    {
        var entry = dbContext.Entry(entity);
        bool tracked = entry.State != EntityState.Detached;
        var properties = new List<RenamePropertySnapshot>(propertyNames.Length);
        foreach (string name in propertyNames)
        {
            System.Reflection.PropertyInfo property = entity.GetType().GetProperty(name)!;
            object? current = property.GetValue(entity);
            object? original = current;
            bool isModified = false;
            if (tracked)
            {
                var propertyEntry = entry.Property(name);
                original = propertyEntry.OriginalValue;
                isModified = propertyEntry.IsModified;
            }

            properties.Add(new RenamePropertySnapshot(name, current, original, isModified));
        }

        return new RenameEntitySnapshot(entity, entry.State, properties);
    }

    private void RestoreRenameCallerGraph(RenameCallerGraphSnapshot snapshot)
    {
        RestoreRenameEntitySnapshot(snapshot.Manga);
        RestoreRenameEntitySnapshot(snapshot.Chapter);
    }

    private void RestoreRenameEntitySnapshot(RenameEntitySnapshot snapshot)
    {
        foreach (RenamePropertySnapshot property in snapshot.Properties)
        {
            snapshot
                .Entity.GetType()
                .GetProperty(property.Name)!
                .SetValue(snapshot.Entity, property.CurrentValue);
        }

        var entry = dbContext.Entry(snapshot.Entity);
        if (snapshot.State == EntityState.Detached || entry.State == EntityState.Detached)
        {
            return;
        }

        if (snapshot.State == EntityState.Unchanged)
        {
            entry.State = EntityState.Unchanged;
            return;
        }

        foreach (RenamePropertySnapshot property in snapshot.Properties)
        {
            var propertyEntry = entry.Property(property.Name);
            propertyEntry.CurrentValue = property.CurrentValue;
            propertyEntry.OriginalValue = property.OriginalValue;
            propertyEntry.IsModified = property.IsModified;
        }

        if (entry.State != snapshot.State)
        {
            entry.State = snapshot.State;
        }
    }

    private void MarkRenameCallerGraphClean(Manga manga, Chapter chapter)
    {
        MarkTrackedPropertiesClean(manga, nameof(Manga.PrimaryTitle));
        MarkTrackedPropertiesClean(
            chapter,
            nameof(Chapter.FileName),
            nameof(Chapter.RelativePath),
            nameof(Chapter.IsUpscaled),
            nameof(Chapter.UpscalerProfileId),
            nameof(Chapter.ModifiedAt)
        );
    }

    /// <summary>
    ///     Marks only the committed properties as clean (OriginalValue = CurrentValue, IsModified =
    ///     false) while leaving unrelated pending edits on the caller's tracked entity intact.
    /// </summary>
    private void MarkTrackedPropertiesClean(object entity, params string[] propertyNames)
    {
        if (propertyNames.Length == 0)
        {
            return;
        }

        var entry = dbContext.Entry(entity);
        if (entry.State is EntityState.Detached or EntityState.Added or EntityState.Deleted)
        {
            return;
        }

        var names = new HashSet<string>(propertyNames, StringComparer.Ordinal);
        bool otherModified = false;
        foreach (var property in entry.Properties)
        {
            if (names.Contains(property.Metadata.Name))
            {
                continue;
            }

            if (property.IsModified)
            {
                otherModified = true;
                break;
            }
        }

        foreach (string name in propertyNames)
        {
            var property = entry.Property(name);
            if (property.Metadata.IsKey())
            {
                // Key properties are never marked modified; touching them can break identity.
                property.IsModified = false;
                continue;
            }

            property.OriginalValue = property.CurrentValue;
            property.IsModified = false;
        }

        if (entry.State == EntityState.Modified && !otherModified)
        {
            entry.State = EntityState.Unchanged;
        }
    }
}
