using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Schedules library integrity recovery without stacking duplicate pending checks: if the library
/// already has a <see cref="PersistedTaskStatus.Pending" />
/// <see cref="LibraryIntegrityCheckTask" />, nothing new is enqueued. A check that is currently
/// <see cref="PersistedTaskStatus.Processing" /> does not block enqueueing one pending follow-up,
/// so recovery changes that happen while a check is running are not lost.
/// </summary>
/// <remarks>
/// <para>
/// Deduplication is two-layered and assumes single-server ownership of the library: an in-process
/// gate serializes the persisted-task query and the enqueue for one library so concurrent callers
/// cannot both observe "no pending check" and enqueue duplicates, and the persisted task rows carry
/// deduplication across processes. The gates are process-local, so multi-instance deployments rely
/// on the persisted pending row (with its own query/enqueue race) for cross-instance deduplication.
/// </para>
/// <para>
/// The gates are removed when a library is deleted so a long-running process does not retain one
/// gate per removed library.
/// </para>
/// </remarks>
public static class LibraryIntegrityRecoveryScheduler
{
    // Serializes the existing-task query and the enqueue for one library so concurrent callers
    // cannot both observe "no pending check" and enqueue duplicates. The gates are process-local
    // (single-instance serialization); multi-instance deployments still rely on the persisted task
    // rows for deduplication. They are removed when a library is deleted so a long-running process
    // does not retain one gate per removed library.
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> LibraryGates = new();

    /// <summary>
    /// Drops the in-memory gate for a deleted library. The semaphore is not disposed because an
    /// in-flight <see cref="TryEnqueueAsync" /> call may still hold or release it; once unreachable
    /// it is reclaimed by the GC.
    /// </summary>
    public static bool ForgetLibrary(int libraryId) => LibraryGates.TryRemove(libraryId, out _);

    /// <summary>
    /// Enqueues a <see cref="LibraryIntegrityCheckTask"/> for <paramref name="library"/> unless one
    /// is already pending in the persisted task table. A currently processing check does not block
    /// enqueueing one pending follow-up. Returns true only when a task was actually enqueued; null
    /// inputs, skipped duplicates and enqueue/query failures are logged and return false without
    /// throwing.
    /// </summary>
    public static async Task<bool> TryEnqueueAsync(
        ApplicationDbContext dbContext,
        ITaskQueue? taskQueue,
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

        if (taskQueue is null)
        {
            logger.LogWarning(
                "Cannot enqueue library integrity recovery for library {LibraryId}: no task queue is registered.",
                library.Id
            );
            return false;
        }

        SemaphoreSlim gate = LibraryGates.GetOrAdd(library.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                bool alreadyScheduled = await PersistedTaskQueries
                    .ForTaskTypeAndLibrary<LibraryIntegrityCheckTask>(
                        dbContext,
                        library.Id,
                        [PersistedTaskStatus.Pending]
                    )
                    .AnyAsync(cancellationToken);
                if (alreadyScheduled)
                {
                    logger.LogDebug(
                        "Skipping library integrity recovery for library {LibraryId}: a check is already pending.",
                        library.Id
                    );
                    return false;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not check for an existing library integrity check for library {LibraryId}; scheduling a recovery check anyway.",
                    library.Id
                );
            }

            Task? enqueueTask = null;
            try
            {
                enqueueTask = taskQueue.EnqueueAsync(new LibraryIntegrityCheckTask(library));
                // ITaskQueue.EnqueueAsync takes no token and may block on its enqueue semaphore or
                // a hung database; bound it with the caller's token so a shutdown/cancellation grace
                // period still releases the per-library gate instead of holding it forever.
                await enqueueTask.WaitAsync(cancellationToken);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (enqueueTask is not null)
                {
                    _ = enqueueTask.ContinueWith(
                        static task => _ = task.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted
                            | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                }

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
        finally
        {
            gate.Release();
        }
    }
}
