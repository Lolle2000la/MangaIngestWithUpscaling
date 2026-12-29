using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

public class RenameUpscaledChaptersSeriesTask : BaseTask, IChapterTask
{
    public RenameUpscaledChaptersSeriesTask() { }

    public RenameUpscaledChaptersSeriesTask(int chapterId, string chapterFullPath, string newTitle)
    {
        ChapterId = chapterId;
        ChapterFileName = Path.GetFileName(chapterFullPath);
        ChapterFullPath = chapterFullPath;
        NewTitle = newTitle;
    }

    public override int RetryFor { get; set; } = 0;

    public int ChapterId { get; set; }
    public string? ChapterFileName { get; set; }

    /// <summary>
    /// Full path to the chapter file.
    /// This is necessary if the rename operation comes after moving the chapter to a new library.
    /// This might especially be the case if the manga was moved to another library or merged with another manga in a different library.
    /// </summary>
    public string ChapterFullPath { get; set; } = string.Empty;

    public string NewTitle { get; set; } = string.Empty;

    /// <summary>
    ///     Test seam invoked after the read-lease preflight succeeds and before the held preflight
    ///     session is acquired, so tests can simulate a concurrent library-root change.
    /// </summary>
    internal Action? AfterPreflightValidatedForTests { get; set; }

    private sealed record SeriesTaskPreflightValue(
        OriginalArchiveIndex? Index,
        string? RefusalReason
    );

    private static ApplicationDbContext CreateFreshContext(ApplicationDbContext dbContext) =>
        ChapterMergePendingRecovery.TryCreateFreshDbContext(dbContext)
        ?? throw new InvalidOperationException(
            "A fresh ApplicationDbContext could not be created for the rename upscaled chapter task; refusing fail-closed instead of using the shared context."
        );

    private static bool RootsEqual(Library left, Library right) =>
        LibraryRootSet
            .Create(LibraryMutationValidation.ConfiguredRoots(left))
            .Equals(LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(right)));

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var logger = services.GetRequiredService<ILogger<RenameUpscaledChaptersSeriesTask>>();
        var localizer = services.GetRequiredService<
            IStringLocalizer<RenameUpscaledChaptersSeriesTask>
        >();
        var fileSystem = services.GetRequiredService<IFileSystem>();
        IDeletionMarkerQuery deletionMarkers = services.GetRequiredService<IDeletionMarkerQuery>();
        IOriginalArchiveIndexCache? indexCache = services.GetService<IOriginalArchiveIndexCache>();

        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        Chapter? chapter;
        await using (ApplicationDbContext initialReadContext = CreateFreshContext(dbContext))
        {
            chapter = await initialReadContext
                .Chapters.AsNoTracking()
                .Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == ChapterId, cancellationToken);
        }

        if (chapter == null)
        {
            throw new InvalidOperationException(localizer["Error_ChapterNotFound"]);
        }

        if (!chapter.IsUpscaled)
        {
            return;
        }

        if (chapter.Manga?.Library?.UpscaledLibraryPath == null)
        {
            throw new InvalidOperationException(localizer["Error_UpscaledLibraryPathNotSet"]);
        }

        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.Manga.Library.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': {rootDecision.Reason}. No files were moved or deleted.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        Library currentLibrary = chapter.Manga.Library;
        IChapterMergePostCommitRecoveryService? postCommitRecovery =
            services.GetService<IChapterMergePostCommitRecoveryService>();
        if (
            ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(
                ChapterMergePendingRecovery.BuildRelevantJournalScopes(
                    currentLibrary,
                    [chapter],
                    [chapter.Manga.PrimaryTitle, NewTitle]
                )
            )
        )
        {
            ChapterMergePendingRecoverySummary journalRecovery;
            await using (ApplicationDbContext recoveryContext = CreateFreshContext(dbContext))
            {
                journalRecovery = await ChapterMergePendingRecovery.RecoverLibraryAsync(
                    recoveryContext,
                    currentLibrary,
                    logger,
                    cancellationToken,
                    postCommitRecovery is null ? null : postCommitRecovery.HandleAsync
                );
            }
            if (journalRecovery.NeedsAttention)
            {
                string refusal =
                    $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': pending merge/revert journal recovery needs attention ({journalRecovery.ConflictReason}). No files were moved or deleted.";
                logger.LogError(refusal);
                throw new InvalidOperationException(refusal);
            }
        }

        string origChapterPath = ChapterFullPath;
        if (!File.Exists(origChapterPath))
        {
            throw new InvalidOperationException(localizer["Error_ChapterFileNotFound"]);
        }

        // A library move or merge enqueues this task with the upscaled archive still at its old
        // library's upscaled path while the chapter row already points at the new library. The
        // preflight resolves both the current and any source library freshly and combines only
        // validated snapshots taken under the shared read lease, so a stale or incomplete index
        // fails closed instead of authorizing a mutation.
        MangaMetadataChanger.UscaledSourceLibrary? sourceLibrary = null;
        OriginalArchivePreflightEvaluation<SeriesTaskPreflightValue> preflightEvaluation;
        await using (ApplicationDbContext preflightContext = CreateFreshContext(dbContext))
        {
            preflightEvaluation = await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                preflightContext,
                async ct =>
                {
                    await using ApplicationDbContext resolveContext = CreateFreshContext(dbContext);
                    Chapter? freshChapter = await resolveContext
                        .Chapters.AsNoTracking()
                        .Include(c => c.Manga)
                            .ThenInclude(m => m.Library)
                        .FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
                    Library? freshLibrary = freshChapter?.Manga?.Library;
                    if (freshLibrary is null)
                    {
                        return Array.Empty<Library>();
                    }

                    MangaMetadataChanger.UscaledSourceLibrary? resolvedSource = null;
                    if (
                        !string.IsNullOrWhiteSpace(freshLibrary.UpscaledLibraryPath)
                        && !ArchiveFileSafety.IsStrictlyUnderDirectory(
                            origChapterPath,
                            freshLibrary.UpscaledLibraryPath
                        )
                    )
                    {
                        resolvedSource =
                            await MangaMetadataChanger.TryResolveUpscaledSourceLibraryAsync(
                                resolveContext,
                                freshLibrary,
                                origChapterPath,
                                ct
                            );
                    }

                    currentLibrary = freshLibrary;
                    sourceLibrary = resolvedSource;
                    return resolvedSource is null
                        ? new[] { freshLibrary }
                        : new[] { freshLibrary, resolvedSource.Library };
                },
                logger,
                (indexes, _) =>
                {
                    Library current = currentLibrary;
                    MangaMetadataChanger.UscaledSourceLibrary? source = sourceLibrary;
                    if (!indexes.TryGetValue(current.Id, out OriginalArchiveIndex? currentIndex))
                    {
                        return Task.FromResult(
                            new SeriesTaskPreflightValue(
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
                                new SeriesTaskPreflightValue(
                                    null,
                                    $"the original archive index for the current library is incomplete ({currentIndex.FailureReason ?? "unknown"})"
                                )
                            );
                        }

                        return Task.FromResult(new SeriesTaskPreflightValue(currentIndex, null));
                    }

                    if (
                        !indexes.TryGetValue(
                            source.Library.Id,
                            out OriginalArchiveIndex? sourceIndex
                        )
                    )
                    {
                        return Task.FromResult(
                            new SeriesTaskPreflightValue(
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
                    OriginalArchiveIndex combinedOriginals = OriginalArchiveIndex.Combine(
                        currentIndex,
                        sourceIndex,
                        combinedRoots
                    );
                    if (
                        !currentIndex.IsComplete
                        || !sourceIndex.IsComplete
                        || !combinedOriginals.IsComplete
                    )
                    {
                        return Task.FromResult(
                            new SeriesTaskPreflightValue(
                                null,
                                $"the combined original archive index for the cross-library source '{source.Root}' is incomplete (current: {currentIndex.FailureReason ?? "complete"}, source: {sourceIndex.FailureReason ?? "complete"}, combined: {combinedOriginals.FailureReason ?? "complete"})"
                            )
                        );
                    }

                    return Task.FromResult(new SeriesTaskPreflightValue(combinedOriginals, null));
                },
                cancellationToken,
                indexCache: indexCache
            );
        }

        if (!preflightEvaluation.Succeeded || preflightEvaluation.Value.Index is null)
        {
            string? refusalReason = preflightEvaluation.Value?.RefusalReason;
            string message =
                refusalReason is not null
                && refusalReason.StartsWith(
                    "the combined original archive index",
                    StringComparison.Ordinal
                )
                    ? $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': {refusalReason}. No files were moved or deleted."
                    : $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': no complete fresh versioned original archive index is available under the library mutation gate for pre-flight validation. No files were moved or deleted.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        OriginalArchiveIndex protectedOriginals = preflightEvaluation.Value.Index;
        AfterPreflightValidatedForTests?.Invoke();
        chapter.Manga!.Library = currentLibrary;
        chapter.Manga.LibraryId = currentLibrary.Id;

        // Pre-flight evaluation must run against an index freshly loaded and validated under the
        // held library mutation gate. A snapshot captured before a completed mutation is replaced by
        // that fresh load instead of causing a stale refusal; if no fresh versioned snapshot can be
        // obtained the task still fails closed.
        string?[] preflightRoots = LibraryMutationValidation
            .ConfiguredRoots(currentLibrary)
            .Concat(
                sourceLibrary is null
                    ? Array.Empty<string?>()
                    : LibraryMutationValidation.ConfiguredRoots(sourceLibrary.Library)
            )
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        LibraryMutationSession? acquiredPreflightSession =
            await LibraryMutationSession.TryAcquireAsync(
                preflightRoots,
                snapshot: protectedOriginals,
                freshOriginalsLoader: async ct =>
                {
                    OriginalArchiveIndex currentOriginals;
                    await using (
                        ApplicationDbContext currentLoadContext = CreateFreshContext(dbContext)
                    )
                    {
                        currentOriginals = indexCache is not null
                            ? await indexCache.GetOrLoadAsync(
                                currentLoadContext,
                                currentLibrary,
                                ct
                            )
                            : await OriginalArchiveIndex.LoadForLibraryAsync(
                                currentLoadContext,
                                currentLibrary,
                                ct
                            );
                    }

                    if (sourceLibrary is null)
                    {
                        return currentOriginals;
                    }

                    OriginalArchiveIndex sourceOriginals;
                    await using (
                        ApplicationDbContext sourceLoadContext = CreateFreshContext(dbContext)
                    )
                    {
                        sourceOriginals = indexCache is not null
                            ? await indexCache.GetOrLoadAsync(
                                sourceLoadContext,
                                sourceLibrary.Library,
                                ct
                            )
                            : await OriginalArchiveIndex.LoadForLibraryAsync(
                                sourceLoadContext,
                                sourceLibrary.Library,
                                ct
                            );
                    }

                    string?[] combinedRoots = LibraryMutationValidation
                        .ConfiguredRoots(currentLibrary)
                        .Concat(LibraryMutationValidation.ConfiguredRoots(sourceLibrary.Library))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    return OriginalArchiveIndex.Combine(
                        currentOriginals,
                        sourceOriginals,
                        combinedRoots
                    );
                },
                logger,
                cancellationToken,
                // The pre-flight snapshot was just loaded from the same library object the loader
                // closure would re-read, so reusing it under the held gate loses no detection; a
                // stale or uncovered snapshot still reloads through the supplied loader.
                reuseValidatedSnapshot: true
            );
        if (acquiredPreflightSession is null)
        {
            string message =
                $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': no complete fresh versioned original archive index is available under the library mutation gate for pre-flight validation. No files were moved or deleted.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        // The library gate is held continuously from the fresh-row revalidation below through the
        // relocation: Apply shares this session's batch (its held-batch branch never re-acquires the
        // gate), so a deletion or library move that commits after the checks below cannot interleave
        // with the file move. The validated snapshot is handed to Apply for reuse instead of a
        // reload; Apply re-validates it under the held batch, so a snapshot that went stale in the
        // meantime still fails closed to a fresh load. The session's disposal publishes the batch's
        // single mutation version bump while the gate is still held.
        await using (LibraryMutationSession preflightSession = acquiredPreflightSession)
        {
            await using ApplicationDbContext freshReadContext = CreateFreshContext(dbContext);
            Chapter? freshChapter = await freshReadContext
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == chapter.Id, cancellationToken);
            if (
                freshChapter is null
                || !freshChapter.IsUpscaled
                || freshChapter.MangaId != chapter.MangaId
                || !string.Equals(freshChapter.FileName, chapter.FileName, StringComparison.Ordinal)
                || !string.Equals(
                    freshChapter.RelativePath,
                    chapter.RelativePath,
                    StringComparison.Ordinal
                )
            )
            {
                string refusal =
                    $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': the chapter row changed or disappeared while waiting for the library mutation gate. No files were moved or deleted.";
                logger.LogError(refusal);
                throw new InvalidOperationException(refusal);
            }

            // Orphan-free invariant: an active deletion marker owns this chapter's (or its
            // manga's) files — the deletion flow removes them and only then clears the marker.
            // Refuse to move/rename them instead of recreating files for a chapter being deleted.
            // The marker timing differs by deletion kind: a queued manga deletion registers its
            // marker while its task row is active, before the deletion task takes this gate, while
            // an inline chapter deletion registers its marker under the held gate. This validation
            // runs under the same held gate, so a marker visible here still wins.
            bool deletionMarked =
                deletionMarkers.IsChapterMarkedForDeletion(chapter.Id)
                || deletionMarkers.IsMangaMarkedForDeletion(freshChapter.MangaId);
            if (deletionMarked)
            {
                string refusal =
                    $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': an active deletion marker covers the chapter or its manga. No files were moved or deleted.";
                logger.LogError(refusal);
                throw new InvalidOperationException(refusal);
            }

            Manga? freshManga = await freshReadContext
                .MangaSeries.AsNoTracking()
                .Include(m => m.Library)
                .FirstOrDefaultAsync(m => m.Id == freshChapter.MangaId, cancellationToken);
            Library? freshLibrary = freshManga?.Library;
            if (
                freshManga is null
                || freshLibrary is null
                || freshManga.LibraryId != currentLibrary.Id
                || !RootsEqual(freshLibrary, currentLibrary)
            )
            {
                string refusal =
                    $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': the library roots changed while waiting for the library mutation gate. No files were moved or deleted.";
                logger.LogError(refusal);
                throw new InvalidOperationException(refusal);
            }

            MangaMetadataChanger.UscaledSourceLibrary? freshSourceLibrary = null;
            if (
                !string.IsNullOrWhiteSpace(freshLibrary.UpscaledLibraryPath)
                && !ArchiveFileSafety.IsStrictlyUnderDirectory(
                    origChapterPath,
                    freshLibrary.UpscaledLibraryPath
                )
            )
            {
                freshSourceLibrary =
                    await MangaMetadataChanger.TryResolveUpscaledSourceLibraryAsync(
                        freshReadContext,
                        freshLibrary,
                        origChapterPath,
                        cancellationToken
                    );
            }

            bool sourceMatches = sourceLibrary is null
                ? freshSourceLibrary is null
                : freshSourceLibrary is not null
                    && freshSourceLibrary.Library.Id == sourceLibrary.Library.Id
                    && ArchiveFileSafety.PathsAreExactlyEqual(
                        freshSourceLibrary.Root,
                        sourceLibrary.Root
                    )
                    && RootsEqual(freshSourceLibrary.Library, sourceLibrary.Library);
            if (!sourceMatches)
            {
                string refusal =
                    $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': the source library roots changed while waiting for the library mutation gate. No files were moved or deleted.";
                logger.LogError(refusal);
                throw new InvalidOperationException(refusal);
            }

            string? chapterUpscaledPath = chapter.UpscaledFullPath;
            OriginalArchiveIndex preflightOriginals = preflightSession.Index;
            ArchiveDecision sourceProtection = preflightSession.Index.Evaluate(
                origChapterPath,
                chapter.Id,
                operationTargetsOwnOriginal: false,
                logger
            );
            ArchiveDecision targetProtection =
                sourceProtection.Action == ArchiveMutationDecision.Proceed
                && !string.IsNullOrWhiteSpace(chapterUpscaledPath)
                    ? preflightSession.Index.Evaluate(
                        chapterUpscaledPath!,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        logger
                    )
                    : sourceProtection;

            if (
                sourceProtection.Action != ArchiveMutationDecision.Proceed
                || targetProtection.Action != ArchiveMutationDecision.Proceed
            )
            {
                string refusalReason =
                    sourceProtection.Action != ArchiveMutationDecision.Proceed
                        ? sourceProtection.Reason
                        : targetProtection.Reason;
                string message =
                    $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': original archive protection refused the upscaled archive path: {refusalReason}. No files were moved or deleted.";
                logger.LogError(message);
                throw new InvalidOperationException(message);
            }

            var metadataChange = services.GetRequiredService<IMangaMetadataChanger>();

            await metadataChange.ApplyMangaTitleToUpscaledAsync(
                chapter,
                NewTitle,
                origChapterPath,
                preflightOriginals,
                heldLibraryBatch: preflightSession.Batch
            );
        }
    }
}
