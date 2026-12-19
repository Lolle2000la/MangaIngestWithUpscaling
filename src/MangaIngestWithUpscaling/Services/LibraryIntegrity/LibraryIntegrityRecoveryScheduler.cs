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
/// Schedules library integrity recovery without stacking duplicate checks: if the library already
/// has a pending or processing <see cref="LibraryIntegrityCheckTask"/>, nothing new is enqueued.
/// </summary>
public static class LibraryIntegrityRecoveryScheduler
{
    // Serializes the existing-task query and the enqueue for one library so concurrent callers
    // cannot both observe "no pending/processing check" and enqueue duplicates. The gates are
    // process-local (single-instance serialization); multi-instance deployments still rely on the
    // persisted task rows for deduplication. They are removed when a library is deleted so a
    // long-running process does not retain one gate per removed library.
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> LibraryGates = new();

    /// <summary>
    /// Drops the in-memory gate for a deleted library. The semaphore is not disposed because an
    /// in-flight <see cref="TryEnqueueAsync" /> call may still hold or release it; once unreachable
    /// it is reclaimed by the GC.
    /// </summary>
    public static bool ForgetLibrary(int libraryId) => LibraryGates.TryRemove(libraryId, out _);

    /// <summary>
    /// Enqueues a <see cref="LibraryIntegrityCheckTask"/> for <paramref name="library"/> unless one
    /// is already pending/processing in the persisted task table. Returns true only when a task was
    /// actually enqueued; null inputs, skipped duplicates and enqueue/query failures are logged and
    /// return false without throwing.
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
                        [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
                    )
                    .AnyAsync(cancellationToken);
                if (alreadyScheduled)
                {
                    logger.LogDebug(
                        "Skipping library integrity recovery for library {LibraryId}: a check is already pending or processing.",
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

            try
            {
                await taskQueue.EnqueueAsync(new LibraryIntegrityCheckTask(library));
                return true;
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
        finally
        {
            gate.Release();
        }
    }
}
