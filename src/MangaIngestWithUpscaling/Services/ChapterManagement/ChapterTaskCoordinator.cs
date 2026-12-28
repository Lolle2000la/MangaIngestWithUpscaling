using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

/// <summary>
///     Best-effort coordination of chapter-scoped queue tasks before a chapter's files are deleted:
///     Pending chapter-scoped tasks are removed from the queue and Processing ones get a cancellation
///     request on their owning processor. Never blocks the deletion waiting for an active upscale to
///     actually stop, and never promises it stopped: the publish-time deletion-marker guard
///     (see <see cref="ChapterPublishGuard" />) is the safety net for output published after this
///     point.
/// </summary>
[RegisterScoped]
public class ChapterTaskCoordinator(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    UnifiedTaskScheduler taskScheduler,
    ILogger<ChapterTaskCoordinator> logger
)
{
    /// <summary>
    ///     Removes Pending and requests cancellation of Processing chapter-scoped tasks (the upscale
    ///     family plus split application) targeting any of <paramref name="chapterIds" />. Every
    ///     failure is logged and skipped so a stuck queue entry cannot wedge a deletion; the caller
    ///     proceeds regardless.
    /// </summary>
    public async Task CancelChapterTasksAsync(
        IReadOnlyCollection<int> chapterIds,
        CancellationToken cancellationToken = default
    )
    {
        if (chapterIds.Count == 0)
        {
            return;
        }

        List<PersistedTask> tasks;
        try
        {
            await using ApplicationDbContext db = await dbContextFactory
                .CreateDbContextAsync(cancellationToken)
                .ConfigureAwait(false);
            tasks = await PersistedTaskQueries
                .ForTaskTypesAndChapters(
                    db,
                    chapterIds,
                    TaskClassifier.ChapterScopedTaskTypeNames,
                    [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
                )
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not load chapter-scoped tasks for chapters {ChapterIds} before file deletion; continuing without queue coordination.",
                string.Join(", ", chapterIds)
            );
            return;
        }

        foreach (PersistedTask task in tasks)
        {
            try
            {
                if (task.Status == PersistedTaskStatus.Pending)
                {
                    // TryCancelPendingAsync is the race-safe conditional cancel: if the task was
                    // claimed (Pending -> Processing) between this load and the cancel, the claim
                    // wins and nothing is deleted out from under an active run. NotCancellable
                    // means the task type refuses pending cancellation. Either way the deletion
                    // proceeds — the publish-time deletion-marker guard is the safety net for any
                    // output a surviving task might still publish.
                    PendingCancelOutcome cancelOutcome = await taskScheduler
                        .TryCancelPendingAsync(task.Id, cancellationToken)
                        .ConfigureAwait(false);
                    if (cancelOutcome == PendingCancelOutcome.Removed)
                    {
                        logger.LogInformation(
                            "Cancelled pending {TaskType} task {TaskId} for chapter {ChapterId} before deletion.",
                            task.Data.GetType().Name,
                            task.Id,
                            TaskClassifier.GetChapterId(task.Data)
                        );
                    }
                    else
                    {
                        logger.LogWarning(
                            "Could not cancel pending {TaskType} task {TaskId} for chapter {ChapterId} before deletion ({Outcome}); the deletion proceeds and the publish-time deletion-marker guard protects the library.",
                            task.Data.GetType().Name,
                            task.Id,
                            TaskClassifier.GetChapterId(task.Data),
                            cancelOutcome
                        );
                    }

                    continue;
                }

                // Processing: request cancellation through the unified task scheduler.
                await taskScheduler
                    .TryCancelRunningAsync(task.Id, cancellationToken)
                    .ConfigureAwait(false);

                logger.LogInformation(
                    "Requested cancellation of processing {TaskType} task {TaskId} for chapter {ChapterId} before deletion; active work is not awaited (the publish-time deletion-marker guard is the safety net).",
                    task.Data.GetType().Name,
                    task.Id,
                    TaskClassifier.GetChapterId(task.Data)
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not coordinate {TaskType} task {TaskId} for chapter {ChapterId} before deletion; continuing.",
                    task.Data.GetType().Name,
                    task.Id,
                    TaskClassifier.GetChapterId(task.Data)
                );
            }
        }
    }
}
