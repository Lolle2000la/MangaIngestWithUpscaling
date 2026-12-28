using System.Text.Json;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.Analysis;

[RegisterScoped]
public class SplitProcessingService(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    ILogger<SplitProcessingService> logger,
    ITaskQueue taskQueue,
    IFileSystem fileSystem,
    ISplitProcessingStateManager stateManager,
    IServiceProvider? services = null
) : ISplitProcessingService
{
    private UnifiedTaskScheduler? Scheduler => services?.GetService<UnifiedTaskScheduler>();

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
        await using ApplicationDbContext db = await dbContextFactory.CreateDbContextAsync(
            cancellationToken
        );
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

            var failureSummary = SummarizeFailure(failedResults);

            // Version and file signature: without them the sweep re-enqueues this chapter every three
            // hours, and a repaired archive could never re-arm.
            var chapterPath = await GetChapterFilePathAsync(db, chapterId, cancellationToken);
            await stateManager.SetFailedAsync(
                chapterId,
                detectorVersion,
                failureSummary,
                ChapterFileSignature.TryCapture(chapterPath),
                db,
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
        var existingFindings = await db
            .StripSplitFindings.Where(f => f.ChapterId == chapterId)
            .ToListAsync(cancellationToken);
        db.StripSplitFindings.RemoveRange(existingFindings);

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
            db.StripSplitFindings.Add(finding);
        }

        await db.SaveChangesAsync(cancellationToken);

        // Use state manager to set appropriate status
        if (resultsWithSplits.Count == 0)
        {
            await stateManager.SetNoSplitsFoundAsync(
                chapterId,
                detectorVersion,
                db,
                cancellationToken
            );
        }
        else
        {
            await stateManager.SetDetectedAsync(chapterId, detectorVersion, db, cancellationToken);
        }

        // Get the status that was just set for logging
        var state = await stateManager.GetStateAsync(chapterId, db, cancellationToken);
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
            var chapter = await db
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
                    db,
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
                    var repairTask = new RepairUpscaleTask(chapter);
                    if (Scheduler is { } scheduler)
                    {
                        await scheduler.EnqueueRepairJobAsync(
                            repairTask.ChapterId,
                            repairTask.UpscalerProfileId,
                            repairTask.FriendlyEntryName,
                            origin: "SplitDetection",
                            cancellationToken: cancellationToken
                        );
                    }
                    else
                    {
                        await taskQueue.EnqueueAsync(repairTask);
                    }
                }
                else
                {
                    var upscaleTask = new UpscaleTask(chapter);
                    if (Scheduler is { } scheduler)
                    {
                        await scheduler.EnqueueUpscaleJobAsync(
                            upscaleTask.ChapterId,
                            upscaleTask.UpscalerProfileId,
                            upscaleTask.UpdateIfProfileNew,
                            upscaleTask.FriendlyEntryName,
                            origin: "SplitDetection",
                            cancellationToken: cancellationToken
                        );
                    }
                    else
                    {
                        await taskQueue.EnqueueAsync(upscaleTask);
                    }
                }
            }
        }
        else if (resultsToProcess.Any())
        {
            // No splits detected, but we still need to proceed with upscaling if configured
            var chapter = await db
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
                    var repairTask = new RepairUpscaleTask(chapter);
                    if (Scheduler is { } scheduler)
                    {
                        await scheduler.EnqueueRepairJobAsync(
                            repairTask.ChapterId,
                            repairTask.UpscalerProfileId,
                            repairTask.FriendlyEntryName,
                            origin: "SplitDetection",
                            cancellationToken: cancellationToken
                        );
                    }
                    else
                    {
                        await taskQueue.EnqueueAsync(repairTask);
                    }
                }
                else
                {
                    var upscaleTask = new UpscaleTask(chapter);
                    if (Scheduler is { } scheduler)
                    {
                        await scheduler.EnqueueUpscaleJobAsync(
                            upscaleTask.ChapterId,
                            upscaleTask.UpscalerProfileId,
                            upscaleTask.UpdateIfProfileNew,
                            upscaleTask.FriendlyEntryName,
                            origin: "SplitDetection",
                            cancellationToken: cancellationToken
                        );
                    }
                    else
                    {
                        await taskQueue.EnqueueAsync(upscaleTask);
                    }
                }
            }
        }
    }

    public async Task QueueSplitDetectionAsync(int chapterId)
    {
        await using ApplicationDbContext db = await dbContextFactory.CreateDbContextAsync();
        var chapter = await db
            .Chapters.Include(c => c.Manga)
            .FirstOrDefaultAsync(c => c.Id == chapterId);

        if (Scheduler is { } scheduler)
        {
            await scheduler.EnqueueSplitPipelineAsync(
                chapterId,
                SplitDetectionService.CURRENT_DETECTOR_VERSION,
                autoApply: false,
                origin: "SplitDetection"
            );
        }
        else if (chapter != null)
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

    public async Task<List<StripSplitFinding>> GetSplitFindingsAsync(
        int chapterId,
        CancellationToken cancellationToken = default
    )
    {
        await using ApplicationDbContext db = await dbContextFactory.CreateDbContextAsync(
            cancellationToken
        );
        return await db
            .StripSplitFindings.AsNoTracking()
            .Where(f => f.ChapterId == chapterId)
            .OrderBy(f => f.PageFileName)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// A short, cause-neutral summary of an all-pages failure for the state row and the UI: page names
    /// only, since a page error can equally come from the archive, the model, or this code.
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

    private static async Task<string?> GetChapterFilePathAsync(
        ApplicationDbContext db,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        var chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        return chapter?.NotUpscaledFullPath;
    }
}
