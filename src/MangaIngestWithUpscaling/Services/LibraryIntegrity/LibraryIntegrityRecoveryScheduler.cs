using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Schedules library integrity recovery without stacking duplicate pending checks through
/// <see cref="UnifiedTaskScheduler" />'s atomic <c>DedupKey</c> handling: if the library already
/// has a pending <see cref="LibraryIntegrityCheckTask" />, nothing new is enqueued. A currently
/// processing check does not block enqueueing one pending follow-up so recovery changes that happen
/// while a check is running are not lost.
/// </summary>
public static class LibraryIntegrityRecoveryScheduler
{
    /// <summary>
    /// Retained as a no-op notification hook for callers that delete a library; deduplication is
    /// owned by <see cref="UnifiedTaskScheduler" /> and requires no per-library in-memory gate.
    /// </summary>
    public static bool ForgetLibrary(int libraryId)
    {
        _ = libraryId;
        return false;
    }

    /// <summary>
    /// Enqueues a deduplicated <see cref="LibraryIntegrityCheckTask" /> for
    /// <paramref name="library" /> through <paramref name="taskScheduler" />. Returns <c>true</c>
    /// only when a new task was enqueued; null inputs, skipped duplicates, and enqueue failures are
    /// logged and return <c>false</c> without throwing.
    /// </summary>
    public static async Task<bool> TryEnqueueAsync(
        UnifiedTaskScheduler taskScheduler,
        Library? library,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        if (library is null)
        {
            logger.LogWarning(
                "Cannot enqueue library integrity recovery: the chapter's library is unavailable."
            );
            return false;
        }

        try
        {
            (bool enqueued, _) = await taskScheduler.TryEnqueueDedupAsync(
                new LibraryIntegrityCheckTask(library),
                origin: "Recovery",
                priorityOverride: UnifiedTaskScheduler.PriorityMaintenance,
                cancellationToken: cancellationToken,
                allowFollowUpWhileProcessing: true
            );
            if (!enqueued)
            {
                logger.LogDebug(
                    "Skipping library integrity recovery for library {LibraryId}: a check is already pending.",
                    library.Id
                );
            }

            return enqueued;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to enqueue library integrity check for library {LibraryId}.",
                library.Id
            );
            return false;
        }
    }
}
