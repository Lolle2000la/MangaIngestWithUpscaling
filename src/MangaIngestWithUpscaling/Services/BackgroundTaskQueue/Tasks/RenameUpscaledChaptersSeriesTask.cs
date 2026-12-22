using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.MetadataHandling;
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

        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == ChapterId, cancellationToken);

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
            ChapterMergePendingRecoverySummary journalRecovery =
                await ChapterMergePendingRecovery.RecoverLibraryAsync(
                    dbContext,
                    currentLibrary,
                    logger,
                    cancellationToken,
                    postCommitRecovery is null ? null : postCommitRecovery.HandleAsync
                );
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

        OriginalArchiveIndex protectedOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            currentLibrary,
            cancellationToken
        );

        // A library move or merge enqueues this task with the upscaled archive still at its old
        // library's upscaled path while the chapter row already points at the new library. Include
        // the old library's originals in the protection index so an internal symlink there to
        // another old-library original is refused before any mutation (Apply re-resolves the same
        // source root for the actual relocation).
        string? currentUpscaledRoot = currentLibrary.UpscaledLibraryPath;
        MangaMetadataChanger.UscaledSourceLibrary? sourceLibrary = null;
        if (
            !string.IsNullOrWhiteSpace(currentUpscaledRoot)
            && !ArchiveFileSafety.IsStrictlyUnderDirectory(origChapterPath, currentUpscaledRoot)
        )
        {
            sourceLibrary = await MangaMetadataChanger.TryResolveUpscaledSourceLibraryAsync(
                dbContext,
                currentLibrary,
                origChapterPath,
                cancellationToken
            );
            if (sourceLibrary is not null)
            {
                OriginalArchiveIndex sourceLibraryOriginals =
                    await OriginalArchiveIndex.LoadForLibraryAsync(
                        dbContext,
                        sourceLibrary.Library,
                        cancellationToken
                    );
                string?[] combinedRoots = LibraryMutationValidation
                    .ConfiguredRoots(currentLibrary)
                    .Concat(LibraryMutationValidation.ConfiguredRoots(sourceLibrary.Library))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                OriginalArchiveIndex combinedOriginals = OriginalArchiveIndex.Combine(
                    protectedOriginals,
                    sourceLibraryOriginals,
                    combinedRoots
                );
                if (
                    !protectedOriginals.IsComplete
                    || !sourceLibraryOriginals.IsComplete
                    || !combinedOriginals.IsComplete
                )
                {
                    string message =
                        $"Refusing to rename upscaled chapter {chapter.Id} ({chapter.FileName}) to title '{NewTitle}': the combined original archive index for the cross-library source '{sourceLibrary.Root}' is incomplete (current: {protectedOriginals.FailureReason ?? "complete"}, source: {sourceLibraryOriginals.FailureReason ?? "complete"}, combined: {combinedOriginals.FailureReason ?? "complete"}). No files were moved or deleted.";
                    logger.LogError(message);
                    throw new InvalidOperationException(message);
                }

                protectedOriginals = combinedOriginals;
            }
        }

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
                    OriginalArchiveIndex currentOriginals =
                        await OriginalArchiveIndex.LoadForLibraryAsync(
                            dbContext,
                            currentLibrary,
                            ct
                        );
                    if (sourceLibrary is null)
                    {
                        return currentOriginals;
                    }

                    OriginalArchiveIndex sourceOriginals =
                        await OriginalArchiveIndex.LoadForLibraryAsync(
                            dbContext,
                            sourceLibrary.Library,
                            ct
                        );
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

        ArchiveDecision sourceProtection;
        ArchiveDecision targetProtection;
        // The validated pre-flight snapshot outlives the session: disposing a LibraryMutationSession
        // only releases its gate batch and never invalidates Index. Handing it to Apply lets the
        // relocation reuse one load per library instead of reloading; Apply re-validates it under the
        // gate it holds, so a snapshot that went stale in the meantime still fails closed to a fresh
        // load.
        OriginalArchiveIndex preflightOriginals;
        await using (LibraryMutationSession preflightSession = acquiredPreflightSession)
        {
            await using ApplicationDbContext? freshReadContext =
                ChapterMergePendingRecovery.TryCreateFreshDbContext(dbContext);
            ApplicationDbContext freshQueryContext = freshReadContext ?? dbContext;
            Chapter? freshChapter = await freshQueryContext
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

            string? chapterUpscaledPath = chapter.UpscaledFullPath;
            preflightOriginals = preflightSession.Index;
            sourceProtection = preflightSession.Index.Evaluate(
                origChapterPath,
                chapter.Id,
                operationTargetsOwnOriginal: false,
                logger
            );
            targetProtection =
                sourceProtection.Action == ArchiveMutationDecision.Proceed
                && !string.IsNullOrWhiteSpace(chapterUpscaledPath)
                    ? preflightSession.Index.Evaluate(
                        chapterUpscaledPath!,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        logger
                    )
                    : sourceProtection;
        }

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
            preflightOriginals
        );
    }
}
