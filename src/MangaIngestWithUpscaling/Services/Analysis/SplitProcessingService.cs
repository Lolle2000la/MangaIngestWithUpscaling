using System.Text.Json;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.Analysis;

[RegisterScoped]
public class SplitProcessingService(
    ApplicationDbContext dbContext,
    ILogger<SplitProcessingService> logger,
    ITaskQueue taskQueue,
    IFileSystem fileSystem,
    ISplitProcessingStateManager stateManager
) : ISplitProcessingService
{
    public async Task ProcessDetectionResultAsync(
        int chapterId,
        SplitDetectionResult result,
        int detectorVersion,
        CancellationToken cancellationToken
    )
    {
        // This overload is for single image processing if needed, but we prefer batch.
        // For now, let's just wrap it in a list.
        await ProcessDetectionResultsAsync(chapterId, [result], detectorVersion, cancellationToken);
    }

    public async Task ProcessDetectionResultsAsync(
        int chapterId,
        IEnumerable<SplitDetectionResult> results,
        int detectorVersion,
        CancellationToken cancellationToken
    )
    {
        var resultList = results.ToList();

        // Check for errors in the results
        var failedResults = resultList.Where(r => !string.IsNullOrWhiteSpace(r.Error)).ToList();
        var successfulResults = resultList.Where(r => string.IsNullOrWhiteSpace(r.Error)).ToList();
        var resultsToProcess = successfulResults;
        var resultsWithSplits = resultsToProcess.Where(r => r.Splits.Count > 0).ToList();

        // A detection failure is terminal only when every page failed. A partial failure still has
        // successful pages, whose outcome is the real result — and most chapters legitimately have no
        // page break at all. Failing the chapter because one page could not be decoded would make a
        // common, healthy result depend on an unrelated page, and DetectSplitCandidatesTask.RetryFor is
        // 1, so the chapter would be abandoned on the next attempt. SetFailedAsync is reserved for the
        // terminal case the detection service documents: every page of the chapter carries a failure.
        bool allPagesFailed = failedResults.Count > 0 && successfulResults.Count == 0;
        if (allPagesFailed)
        {
            var uniqueErrors = failedResults
                .Select(r => $"{Path.GetFileName(r.ImagePath)}: {r.Error}")
                .Distinct();
            var errorMessage = string.Join("; ", uniqueErrors);

            // The stored reason is what a user reads in the UI, so it is a summary of the failure, not the
            // raw tool output: vips' message names the extraction directory DetectSplitCandidatesTask
            // deletes, and a per-page dump only shows the first page's noise inside a table cell.
            var failureSummary = SummarizeFailure(failedResults);

            // Record the version and the bytes the verdict was made on. Without them ShouldProcessAsync
            // cannot tell that this chapter already failed for this detector, and the integrity sweep
            // re-arms detection roughly every three hours forever.
            var chapterPath = await GetChapterFilePathAsync(chapterId, cancellationToken);
            await stateManager.SetFailedAsync(
                chapterId,
                detectorVersion,
                failureSummary,
                ChapterFileSignature.TryCapture(chapterPath),
                null,
                cancellationToken
            );

            logger.LogError(
                "Split detection failed for every image in chapter {ChapterId}. Errors: {Errors}",
                chapterId,
                errorMessage
            );
            throw new InvalidOperationException(
                $"Split detection failed for chapter {chapterId}: {errorMessage}"
            );
        }

        // Log warnings for partial failures
        if (failedResults.Count > 0)
        {
            var uniqueErrors = failedResults
                .Select(r => $"{Path.GetFileName(r.ImagePath)}: {r.Error}")
                .Distinct();
            var errorMessage = string.Join("; ", uniqueErrors);

            logger.LogWarning(
                "Split detection failed for {FailedCount} out of {TotalCount} images in chapter {ChapterId}. These images will be skipped. Errors: {Errors}",
                failedResults.Count,
                resultList.Count,
                chapterId,
                errorMessage
            );
        }

        // Remove existing findings for this chapter to ensure clean state for this version
        var existingFindings = dbContext.StripSplitFindings.Where(f => f.ChapterId == chapterId);
        dbContext.StripSplitFindings.RemoveRange(existingFindings);

        foreach (var res in resultsWithSplits)
        {
            // We use the file name without extension as the identity
            var pageFileName = Path.GetFileNameWithoutExtension(res.ImagePath);

            var finding = new StripSplitFinding
            {
                ChapterId = chapterId,
                PageFileName = pageFileName,
                SplitJson = JsonSerializer.Serialize(res),
                DetectorVersion = detectorVersion,
                CreatedAt = DateTime.UtcNow,
            };
            dbContext.StripSplitFindings.Add(finding);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // Use state manager to set appropriate status
        if (resultsWithSplits.Count == 0)
        {
            await stateManager.SetNoSplitsFoundAsync(
                chapterId,
                detectorVersion,
                null,
                cancellationToken
            );
        }
        else
        {
            await stateManager.SetDetectedAsync(
                chapterId,
                detectorVersion,
                null,
                cancellationToken
            );
        }

        // Get the status that was just set for logging
        var state = await stateManager.GetStateAsync(chapterId, null, cancellationToken);
        var statusForLogging = state?.Status.ToString() ?? "Unknown";

        logger.LogInformation(
            "Processed split detection results for chapter {ChapterId}, version {Version}. Found splits for {Count} images. Status set to {Status}.",
            chapterId,
            detectorVersion,
            resultsWithSplits.Count,
            statusForLogging
        );

        // Check if we should auto-apply (only if there are actual splits to apply)
        if (resultsWithSplits.Count > 0)
        {
            var chapter = await dbContext
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                        .ThenInclude(l => l.UpscalerProfile)
                .Include(c => c.Manga)
                    .ThenInclude(m => m.UpscalerProfilePreference)
                .Include(c => c.UpscalerProfile)
                .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

            if (chapter?.Manga?.Library?.StripDetectionMode == StripDetectionMode.DetectAndApply)
            {
                logger.LogInformation(
                    "Auto-applying splits for chapter {ChapterId} based on library settings.",
                    chapterId
                );
                await taskQueue.EnqueueAsync(new ApplySplitsTask(chapter, detectorVersion));

                // Update status to Processing immediately to reflect the queued task
                await stateManager.SetProcessingAsync(
                    chapterId,
                    detectorVersion,
                    null,
                    cancellationToken
                );
            }
            else if (
                chapter != null
                && chapter.Manga?.Library?.StripDetectionMode == StripDetectionMode.DetectOnly
                && chapter.Manga.Library.UpscaleOnIngest
                && chapter.Manga.ShouldUpscale != false
                && chapter.Manga.Library.UpscalerProfileId != null
            )
            {
                if (
                    chapter.IsUpscaled
                    || (
                        chapter.UpscaledFullPath != null
                        && fileSystem.FileExists(chapter.UpscaledFullPath)
                    )
                )
                {
                    await taskQueue.EnqueueAsync(new RepairUpscaleTask(chapter));
                }
                else
                {
                    await taskQueue.EnqueueAsync(new UpscaleTask(chapter));
                }
            }
        }
        else if (resultsToProcess.Any())
        {
            // No splits detected, but we still need to proceed with upscaling if configured
            var chapter = await dbContext
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                        .ThenInclude(l => l.UpscalerProfile)
                .Include(c => c.Manga)
                    .ThenInclude(m => m.UpscalerProfilePreference)
                .Include(c => c.UpscalerProfile)
                .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

            if (
                chapter != null
                && chapter.Manga?.Library?.UpscaleOnIngest == true
                && chapter.Manga.ShouldUpscale != false
                && chapter.Manga.Library.UpscalerProfileId != null
            )
            {
                if (
                    chapter.IsUpscaled
                    || (
                        chapter.UpscaledFullPath != null
                        && fileSystem.FileExists(chapter.UpscaledFullPath)
                    )
                )
                {
                    await taskQueue.EnqueueAsync(new RepairUpscaleTask(chapter));
                }
                else
                {
                    await taskQueue.EnqueueAsync(new UpscaleTask(chapter));
                }
            }
        }
    }

    public async Task QueueSplitDetectionAsync(int chapterId)
    {
        var chapter = await dbContext
            .Chapters.Include(c => c.Manga)
            .FirstOrDefaultAsync(c => c.Id == chapterId);

        if (chapter != null)
        {
            await taskQueue.EnqueueAsync(
                new DetectSplitCandidatesTask(
                    chapter,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION
                )
            );
        }
        else
        {
            await taskQueue.EnqueueAsync(
                new DetectSplitCandidatesTask(
                    chapterId,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION
                )
            );
        }
    }

    public async Task<List<StripSplitFinding>> GetSplitFindingsAsync(int chapterId)
    {
        return await dbContext
            .StripSplitFindings.Where(f => f.ChapterId == chapterId)
            .OrderBy(f => f.PageFileName)
            .ToListAsync();
    }

    /// <summary>
    /// A short statement of why every page failed, for the state row and the UI. Names the pages that
    /// failed rather than repeating the decoder's message per page: the message embeds the extraction
    /// directory, which is deleted before anyone can look at it.
    /// <para>
    /// The wording claims no cause. A page error can come from a corrupt page, from a model or backend
    /// fault, or from this code's own setup around the model, and <see cref="SplitDetectionResult"/> does
    /// not distinguish them — a summary that said "could not be decoded" would point a user with a healthy
    /// archive at the archive.
    /// </para>
    /// </summary>
    private static string SummarizeFailure(IReadOnlyCollection<SplitDetectionResult> failedResults)
    {
        const int MaxNamedPages = 5;

        var pageNames = failedResults
            .Select(r => Path.GetFileName(r.ImagePath))
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct()
            .ToList();

        if (pageNames.Count == 0)
        {
            return "The detector could not process any page of this chapter.";
        }

        if (pageNames.Count == 1)
        {
            return $"The detector could not process {pageNames[0]}.";
        }

        var named = string.Join(", ", pageNames.Take(MaxNamedPages));
        var remaining = pageNames.Count > MaxNamedPages ? ", …" : string.Empty;
        return $"{pageNames.Count} pages could not be processed ({named}{remaining}).";
    }

    private async Task<string?> GetChapterFilePathAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        var chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        return chapter?.NotUpscaledFullPath;
    }
}
