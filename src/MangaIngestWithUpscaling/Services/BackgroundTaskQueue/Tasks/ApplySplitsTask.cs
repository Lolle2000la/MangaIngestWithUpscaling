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
            // A failed apply must not leave the chapter stuck at Processing: RetryFor is 0 and the UI
            // only offers the action from Detected, so the chapter would wedge until the DB is edited.
            // Mirror detection's failure handling, but keep the exception out of the stored reason: this
            // column is read in the chapter table, and SplitApplicationService's missing-file message
            // embeds the server's absolute library path while a ZipException/IOException means nothing to
            // a user. The full exception, with that path, goes to the log only.
            // No file signature is recorded either: applying reads the findings in the database, not the
            // archive, so a failed apply must never suppress re-detection of the chapter's bytes.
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
