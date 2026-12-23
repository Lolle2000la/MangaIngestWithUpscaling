using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.EntityFrameworkCore;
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
    IChapterChangedNotifier chapterChangedNotifier
) : IMangaMerger
{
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
        List<Manga> activeSourceMangas = [];
        List<int> missingSourceMangas = [];
        MergePreflightPlan? mergePlan = null;
        OriginalArchivePreflightEvaluation<MergePreflightPlan> evaluation;

        // The merge preflight loads every involved library's original archive index optimistically
        // outside any library gate, re-reading the current manga/library/chapter rows and
        // re-running root validation, path resolution, existence probes and protection evaluations
        // on every bounded retry attempt, then briefly revalidates all indexes under one shared
        // read lease inside the helper. No exclusive planning batch is held across index loads or
        // evaluation; writers serialize only against the brief post-validation and the later merge
        // commit batch.
        while (true)
        {
            evaluation = await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                dbContext,
                async token =>
                {
                    var libraries = new List<Library>();
                    var seenLibraryIds = new HashSet<int>();
                    var refreshedLibraries = new Dictionary<int, Library>();
                    var resolvedSources = new List<Manga>();
                    var resolvedMissingSources = new List<int>();

                    bool primaryExists = await ReloadMangaForPlanningAsync(
                        dbContext,
                        primary,
                        refreshedLibraries,
                        token
                    );
                    if (!primaryExists || primary.Library is null)
                    {
                        activeSourceMangas = resolvedSources;
                        missingSourceMangas = resolvedMissingSources;
                        return Array.Empty<Library>();
                    }

                    libraries.Add(primary.Library);
                    seenLibraryIds.Add(primary.Library.Id);

                    foreach (Manga source in sourceCandidates)
                    {
                        bool sourceExists = await ReloadMangaForPlanningAsync(
                            dbContext,
                            source,
                            refreshedLibraries,
                            token
                        );
                        if (!sourceExists)
                        {
                            resolvedMissingSources.Add(source.Id);
                            continue;
                        }

                        resolvedSources.Add(source);
                        if (source.Library is not null && seenLibraryIds.Add(source.Library.Id))
                        {
                            libraries.Add(source.Library);
                        }
                    }

                    activeSourceMangas = resolvedSources;
                    missingSourceMangas = resolvedMissingSources;
                    return libraries;
                },
                logger,
                (indexes, token) =>
                    EvaluateMergePreflightAsync(primary, activeSourceMangas, indexes, token),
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
                            TitlesToTransfer = GetTitlesToTransfer(manga, primary),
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
                            primary.Library!.NotUpscaledLibraryPath,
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
                        TitlesToTransfer = GetTitlesToTransfer(manga, primary),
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
                        TitlesToTransfer = GetTitlesToTransfer(manga, primary),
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

        // Step 2: Perform database operations in a transaction. The library mutation gate for every
        // affected library is held across the commit and the version publication, so a snapshot
        // cannot capture the committed rows with the pre-commit version and a failed/rolled-back
        // transaction publishes nothing.
        string?[] graphRoots = LibraryGraphMutationVersioning.ConfiguredRoots(
            new[] { primary.Library! }
                .Concat(mergeOperations.Select(operation => operation.SourceManga.Library))
                .ToArray()
        );
        LibraryMutationBatch? mergeBatch = null;
        try
        {
            mergeBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                graphRoots,
                cancellationToken
            );
            await using IDbContextTransaction transaction =
                await dbContext.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                // Update chapter associations in the database
                foreach (var operation in mergeOperations)
                {
                    foreach (var chapterMove in operation.ChapterMoves)
                    {
                        chapterMove.Chapter.RelativePath = chapterMove.NewRelativePath;
                        chapterMove.Chapter.Manga = primary;
                        chapterMove.Chapter.MangaId = primary.Id;
                        primary.Chapters.Add(chapterMove.Chapter);
                        operation.SourceManga.Chapters.Remove(chapterMove.Chapter);
                    }
                }

                // Remove mangas that have no chapters left and handle alternative titles
                foreach (var manga in mangasToRemove)
                {
                    var operation = mergeOperations.First(o => o.SourceManga == manga);

                    dbContext.MangaSeries.Remove(manga);

                    // Transfer alternative titles using EF Core's recommended approach
                    // Phase 1: Remove all existing alternative titles from source
                    foreach (var title in manga.OtherTitles.ToList())
                    {
                        manga.OtherTitles.Remove(title);
                    }

                    // Save changes to delete the old entities first
                    await dbContext.SaveChangesAsync(cancellationToken);

                    // Phase 2: Create new alternative title entities with correct principal
                    foreach (var titleText in operation.TitlesToTransfer)
                    {
                        // Avoid duplicates across multiple merged sources in the same transaction
                        if (
                            !primary.OtherTitles.Any(t =>
                                string.Equals(t.Title, titleText, StringComparison.Ordinal)
                            )
                        )
                        {
                            primary.OtherTitles.Add(
                                new MangaAlternativeTitle
                                {
                                    Title = titleText,
                                    Manga = primary,
                                    MangaId = primary.Id,
                                }
                            );
                        }
                    }
                }

                // Save all database changes
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                mergeBatch.PublishMutationVersion();
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(cancellationToken);
                logger.LogError(
                    ex,
                    "Database transaction failed during manga merge. Rolling back."
                );
                throw;
            }
        }
        finally
        {
            mergeBatch?.Dispose();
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
        Library seedTargetLibrary = primary.Library!;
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
            Library targetLibrary = primary.Library!;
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
                            primary.PrimaryTitle!,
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
                        && primary.Library?.UpscaledLibraryPath != null
                    )
                    {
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
                                primary.PrimaryTitle!,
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
                                "Failed to update metadata of upscaled chapter {fileName} in {MangaId}.",
                                chapterMove.Chapter.FileName,
                                operation.SourceManga.Id
                            );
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
            Library uniqueLibrary in sourceCandidates
                .Select(m => m.Library)
                .Where(library => library is not null)
                .Distinct()
        )
        {
            string cleanupSlot =
                primary.Library is not null && AreSameLibrary(uniqueLibrary, primary.Library)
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
            OriginalArchiveIndex live = await OriginalArchiveIndex.LoadForLibraryAsync(
                dbContext,
                library,
                ct
            );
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
                ct => OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct)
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
                )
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
                )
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
                )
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

        return new MergePreflightPlan(sourcePlans, primaryLibrary, null);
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

    private static async Task<bool> ReloadMangaForPlanningAsync(
        ApplicationDbContext dbContext,
        Manga manga,
        Dictionary<int, Library> refreshedLibraries,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext =
            ChapterMergePendingRecovery.TryCreateFreshDbContext(dbContext);
        ApplicationDbContext queryContext = freshContext ?? dbContext;
        Manga? fresh = await queryContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstOrDefaultAsync(m => m.Id == manga.Id, cancellationToken);
        if (fresh is null)
        {
            return false;
        }

        if (dbContext.Entry(manga).State == EntityState.Detached)
        {
            dbContext.MangaSeries.Attach(manga);
        }

        dbContext.Entry(manga).CurrentValues.SetValues(fresh);

        Library? library = null;
        if (fresh.Library is not null)
        {
            library = ResolveTrackedLibrary(dbContext, fresh.Library, refreshedLibraries);
        }

        manga.Library = library!;
        RefreshChaptersCollection(dbContext, manga, fresh.Chapters);
        RefreshOtherTitlesCollection(dbContext, manga, fresh.OtherTitles);
        return true;
    }

    private static Library ResolveTrackedLibrary(
        ApplicationDbContext dbContext,
        Library freshLibrary,
        Dictionary<int, Library> refreshedLibraries
    )
    {
        if (refreshedLibraries.TryGetValue(freshLibrary.Id, out Library? alreadyRefreshed))
        {
            return alreadyRefreshed;
        }

        Library? tracked = dbContext
            .ChangeTracker.Entries<Library>()
            .Select(entry => entry.Entity)
            .FirstOrDefault(library => library.Id == freshLibrary.Id);
        if (tracked is null)
        {
            tracked = new Library { Id = freshLibrary.Id };
            dbContext.Libraries.Attach(tracked);
        }
        else if (dbContext.Entry(tracked).State == EntityState.Detached)
        {
            dbContext.Libraries.Attach(tracked);
        }

        dbContext.Entry(tracked).CurrentValues.SetValues(freshLibrary);
        refreshedLibraries[freshLibrary.Id] = tracked;
        return tracked;
    }

    private static void RefreshChaptersCollection(
        ApplicationDbContext dbContext,
        Manga manga,
        IReadOnlyList<Chapter> freshChapters
    )
    {
        var trackedById = new Dictionary<int, Chapter>();
        foreach (
            var entry in dbContext
                .ChangeTracker.Entries<Chapter>()
                .Where(entry => entry.State is EntityState.Unchanged or EntityState.Modified)
        )
        {
            trackedById[entry.Entity.Id] = entry.Entity;
        }

        var desired = new List<Chapter>(freshChapters.Count);
        foreach (Chapter fresh in freshChapters)
        {
            if (!trackedById.TryGetValue(fresh.Id, out Chapter? tracked))
            {
                tracked = new Chapter { Id = fresh.Id, Manga = manga };
                dbContext.Chapters.Attach(tracked);
                trackedById[fresh.Id] = tracked;
            }
            else if (dbContext.Entry(tracked).State == EntityState.Detached)
            {
                dbContext.Chapters.Attach(tracked);
            }

            dbContext.Entry(tracked).CurrentValues.SetValues(fresh);
            tracked.Manga = manga;
            desired.Add(tracked);
        }

        var desiredIds = desired.Select(chapter => chapter.Id).ToHashSet();
        foreach (Chapter existing in manga.Chapters.ToList())
        {
            if (desiredIds.Contains(existing.Id))
            {
                continue;
            }

            if (dbContext.Entry(existing).State != EntityState.Detached)
            {
                dbContext.Entry(existing).State = EntityState.Detached;
            }

            manga.Chapters.Remove(existing);
        }

        foreach (Chapter chapter in desired)
        {
            if (!manga.Chapters.Contains(chapter))
            {
                manga.Chapters.Add(chapter);
            }
        }
    }

    private static void RefreshOtherTitlesCollection(
        ApplicationDbContext dbContext,
        Manga manga,
        IReadOnlyList<MangaAlternativeTitle> freshTitles
    )
    {
        var desiredByTitle = new Dictionary<string, MangaAlternativeTitle>(StringComparer.Ordinal);
        foreach (MangaAlternativeTitle fresh in freshTitles)
        {
            MangaAlternativeTitle? tracked = manga.OtherTitles.FirstOrDefault(title =>
                string.Equals(title.Title, fresh.Title, StringComparison.Ordinal)
            );
            if (tracked is null)
            {
                tracked = new MangaAlternativeTitle
                {
                    Title = fresh.Title,
                    Manga = manga,
                    MangaId = manga.Id,
                    CreatedAt = fresh.CreatedAt,
                };
                dbContext.MangaAlternativeTitles.Attach(tracked);
            }
            else
            {
                tracked.Manga = manga;
                tracked.MangaId = manga.Id;
            }

            desiredByTitle[fresh.Title] = tracked;
        }

        foreach (MangaAlternativeTitle existing in manga.OtherTitles.ToList())
        {
            if (desiredByTitle.ContainsKey(existing.Title))
            {
                continue;
            }

            if (dbContext.Entry(existing).State != EntityState.Detached)
            {
                dbContext.Entry(existing).State = EntityState.Detached;
            }

            manga.OtherTitles.Remove(existing);
        }

        foreach (MangaAlternativeTitle title in desiredByTitle.Values)
        {
            if (!manga.OtherTitles.Contains(title))
            {
                manga.OtherTitles.Add(title);
            }
        }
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
        MergePlanningRefusal? PrimaryRootFailure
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
