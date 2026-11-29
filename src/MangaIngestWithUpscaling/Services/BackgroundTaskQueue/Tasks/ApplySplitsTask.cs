using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

public class ApplySplitsTask : BaseTask, IChapterTask
{
    public int ChapterId { get; set; }
    public int DetectorVersion { get; set; }
    public string FriendlyEntryName { get; set; } = string.Empty;

    public override int RetryFor { get; set; } = 0;

    public ApplySplitsTask() { }

    public ApplySplitsTask(int chapterId, int detectorVersion)
    {
        ChapterId = chapterId;
        DetectorVersion = detectorVersion;
    }

    public ApplySplitsTask(Chapter chapter, int detectorVersion)
    {
        ChapterId = chapter.Id;
        DetectorVersion = detectorVersion;
        FriendlyEntryName =
            $"Applying splits for {chapter.FileName} of {chapter.Manga?.PrimaryTitle ?? "Unknown"}";
    }

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var splitApplicationService = services.GetRequiredService<ISplitApplicationService>();
        try
        {
            await splitApplicationService.ApplySplitsAsync(
                ChapterId,
                DetectorVersion,
                cancellationToken
            );
        }
        catch (OperationCanceledException)
        {
            // Cancellation is not a failure; leave the state for the retry/requeue path.
            throw;
        }
        catch (Exception ex)
        {
            // A failed apply must not wedge the chapter at Processing (RetryFor is 0, and the UI only
            // offers the action from Detected). The stored reason stays a summary: the missing-file
            // message embeds the server's absolute path, which the chapter table must not show. No file
            // signature either — applying reads the database, not the archive, so it must not suppress
            // re-detection of the chapter's bytes.
            var logger = services.GetRequiredService<ILogger<ApplySplitsTask>>();
            logger.LogError(
                ex,
                "Applying the detected splits for chapter {ChapterId} (version {Version}) failed.",
                ChapterId,
                DetectorVersion
            );

            var reason =
                ex is FileNotFoundException
                    ? "The chapter's archive could not be found; it may have been moved or deleted."
                    : "Rebuilding the chapter's archive failed.";

            var stateManager = services.GetRequiredService<ISplitProcessingStateManager>();
            await stateManager.SetFailedAsync(
                ChapterId,
                DetectorVersion,
                reason,
                null,
                null,
                CancellationToken.None
            );
            throw;
        }
    }
}
