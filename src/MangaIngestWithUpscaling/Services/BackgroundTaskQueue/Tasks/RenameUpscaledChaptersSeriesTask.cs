using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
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

        string origChapterPath = ChapterFullPath;
        if (!File.Exists(origChapterPath))
        {
            throw new InvalidOperationException(localizer["Error_ChapterFileNotFound"]);
        }

        OriginalArchiveIndex protectedOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            chapter.Manga.Library,
            cancellationToken
        );

        // A library move or merge enqueues this task with the upscaled archive still at its old
        // library's upscaled path while the chapter row already points at the new library. Include
        // the old library's originals in the protection index so an internal symlink there to
        // another old-library original is refused before any mutation (Apply re-resolves the same
        // source root for the actual relocation).
        string? currentUpscaledRoot = chapter.Manga.Library.UpscaledLibraryPath;
        if (
            !string.IsNullOrWhiteSpace(currentUpscaledRoot)
            && !ArchiveFileSafety.IsStrictlyUnderDirectory(origChapterPath, currentUpscaledRoot)
        )
        {
            MangaMetadataChanger.UscaledSourceLibrary? sourceLibrary =
                await MangaMetadataChanger.TryResolveUpscaledSourceLibraryAsync(
                    dbContext,
                    chapter.Manga.Library,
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
                OriginalArchiveIndex combinedOriginals = OriginalArchiveIndex.Combine(
                    protectedOriginals,
                    sourceLibraryOriginals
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

        ArchiveDecision sourceProtection = protectedOriginals.Evaluate(
            origChapterPath,
            chapter.Id,
            operationTargetsOwnOriginal: false,
            logger
        );
        string? chapterUpscaledPath = chapter.UpscaledFullPath;
        ArchiveDecision targetProtection =
            sourceProtection.Action == ArchiveMutationDecision.Proceed
            && !string.IsNullOrWhiteSpace(chapterUpscaledPath)
                ? protectedOriginals.Evaluate(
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

        await metadataChange.ApplyMangaTitleToUpscaledAsync(chapter, NewTitle, origChapterPath);
    }
}
