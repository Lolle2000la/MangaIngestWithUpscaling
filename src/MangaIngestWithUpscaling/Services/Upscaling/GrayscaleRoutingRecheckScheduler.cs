using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Schedules library-wide grayscale-routing rechecks without stacking duplicate pending checks: if
/// the library already has a <see cref="PersistedTaskStatus.Pending" />
/// <see cref="GrayscaleRoutingRecheckTask" />, nothing new is enqueued. A recheck that is currently
/// <see cref="PersistedTaskStatus.Processing" /> does not block enqueueing one pending follow-up,
/// so chapters that become misrouted while a recheck is running are not lost.
/// </summary>
/// <remarks>
/// <para>
/// Deduplication is two-layered and assumes single-server ownership of the library: an in-process
/// gate serializes the persisted-task query and the enqueue for one library so concurrent callers
/// cannot both observe "no pending recheck" and enqueue duplicates, and the persisted task rows
/// carry deduplication across processes. The gates are process-local, so multi-instance deployments
/// rely on the persisted pending row (with its own query/enqueue race) for cross-instance
/// deduplication.
/// </para>
/// <para>
/// The gates are removed when a library is deleted so a long-running process does not retain one
/// gate per removed library.
/// </para>
/// <para>
/// A cancelled/timed-out enqueue task that is still running is tracked per library so a later
/// caller joins and observes it (bounded by a timeout) instead of racing a duplicate insert or
/// silently dropping its own recheck. If the abandoned task completes without inserting a pending
/// recheck, the joining caller proceeds to enqueue one itself; if it is still stuck after the
/// bound, the stale entry is evicted so the recheck is never blocked permanently.
/// </para>
/// </remarks>
public static class GrayscaleRoutingRecheckScheduler
{
    // Upper bound on how long a later caller joins an abandoned in-flight enqueue before evicting
    // it. The abandoned call may be blocked on a hung queue/database that ignores cancellation, so
    // waiting forever would turn one stuck enqueue into a permanent recheck outage for the library.
    internal static readonly TimeSpan DefaultInFlightWaitTimeout = TimeSpan.FromSeconds(5);

    // Serializes the existing-task query and the enqueue for one library so concurrent callers
    // cannot both observe "no pending recheck" and enqueue duplicates. The gates are process-local
    // (single-instance serialization); multi-instance deployments still rely on the persisted task
    // rows for deduplication. They are removed when a library is deleted so a long-running process
    // does not retain one gate per removed library.
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> LibraryGates = new();

    // Enqueue tasks abandoned on cancellation/timeout that may still insert a persisted recheck
    // after the caller returned. While one is in flight, another caller for the same library joins
    // it instead of enqueueing a second recheck (the abandoned task may later commit one). The
    // entry is removed when that task completes (or is evicted after a bounded wait), before any
    // future caller can observe "no pending recheck" and enqueue a duplicate.
    private static readonly ConcurrentDictionary<int, Task> InFlightEnqueues = new();

    /// <summary>
    /// Drops the in-memory gate and any abandoned in-flight enqueue tracking for a deleted library.
    /// The semaphore is not disposed because an in-flight <see cref="TryEnqueueAsync" /> call may
    /// still hold or release it; once unreachable it is reclaimed by the GC.
    /// </summary>
    public static bool ForgetLibrary(int libraryId)
    {
        bool gateRemoved = LibraryGates.TryRemove(libraryId, out _);
        bool inFlightRemoved = InFlightEnqueues.TryRemove(libraryId, out _);
        return gateRemoved || inFlightRemoved;
    }

    /// <summary>
    /// Enqueues a <see cref="GrayscaleRoutingRecheckTask"/> for <paramref name="library"/> unless
    /// one is already pending in the persisted task table. A currently processing recheck does not
    /// block enqueueing one pending follow-up. Returns true only when a task was actually enqueued;
    /// null inputs, skipped duplicates and enqueue/query failures are logged and return false
    /// without throwing.
    /// </summary>
    public static async Task<bool> TryEnqueueAsync(
        ApplicationDbContext dbContext,
        ITaskQueue? taskQueue,
        Library? library,
        ILogger logger,
        CancellationToken cancellationToken = default,
        TimeSpan? inFlightWaitTimeout = null
    )
    {
        if (library is null)
        {
            logger.LogWarning(
                "Cannot enqueue grayscale routing recheck: the library is unavailable."
            );
            return false;
        }

        if (taskQueue is null)
        {
            logger.LogWarning(
                "Cannot enqueue grayscale routing recheck for library {LibraryId}: no task queue is registered.",
                library.Id
            );
            return false;
        }

        SemaphoreSlim gate = LibraryGates.GetOrAdd(library.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (InFlightEnqueues.TryGetValue(library.Id, out Task? inFlight))
            {
                await JoinInFlightEnqueueAsync(
                    library.Id,
                    inFlight,
                    inFlightWaitTimeout ?? DefaultInFlightWaitTimeout,
                    logger,
                    cancellationToken
                );
                // Remove the entry only when it still refers to the task we joined; a newer
                // abandoned attempt may have replaced it after eviction and must not be dropped.
                InFlightEnqueues.TryRemove(new KeyValuePair<int, Task>(library.Id, inFlight));
            }

            try
            {
                bool alreadyScheduled = await PersistedTaskQueries
                    .ForTaskTypeAndLibrary<GrayscaleRoutingRecheckTask>(
                        dbContext,
                        library.Id,
                        [PersistedTaskStatus.Pending]
                    )
                    .AnyAsync(cancellationToken);
                if (alreadyScheduled)
                {
                    logger.LogDebug(
                        "Skipping grayscale routing recheck for library {LibraryId}: a recheck is already pending.",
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
                    "Could not check for an existing grayscale routing recheck for library {LibraryId}; scheduling a recheck anyway.",
                    library.Id
                );
            }

            Task? enqueueTask = null;
            try
            {
                enqueueTask = taskQueue.EnqueueAsync(new GrayscaleRoutingRecheckTask(library));
                // ITaskQueue.EnqueueAsync takes no token and may block on its enqueue semaphore or
                // a hung database; bound it with the caller's token so a shutdown/cancellation grace
                // period still returns promptly and releases the per-library gate. If the task is
                // abandoned still running, remember it until it completes so another caller does
                // not observe "no pending recheck" and enqueue a duplicate before the abandoned
                // insert lands.
                await enqueueTask.WaitAsync(cancellationToken);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (enqueueTask is not null)
                {
                    if (enqueueTask.IsCompleted)
                    {
                        // Observe a fault even though the enqueue was abandoned; a successful or
                        // canceled completion has no exception to observe.
                        _ = enqueueTask.Exception;
                    }
                    else
                    {
                        InFlightEnqueues[library.Id] = enqueueTask;
                        _ = enqueueTask.ContinueWith(
                            static (task, state) =>
                            {
                                _ = task.Exception;
                                (ConcurrentDictionary<int, Task> inFlight, int libraryId) = ((
                                    ConcurrentDictionary<int, Task>,
                                    int
                                ))
                                    state!;
                                // Only remove this exact abandoned attempt: an evicted entry may
                                // already have been replaced by a later caller's attempt.
                                inFlight.TryRemove(new KeyValuePair<int, Task>(libraryId, task));
                            },
                            (InFlightEnqueues, library.Id),
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default
                        );
                    }
                }

                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to enqueue grayscale routing recheck for library {LibraryId}.",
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

    /// <summary>
    /// Waits a bounded time for an earlier abandoned enqueue for the same library to settle so this
    /// caller observes its outcome instead of racing its insert. A fault (no persisted row) or a
    /// timeout lets the caller proceed with its own recheck enqueue; caller cancellation propagates
    /// and keeps the in-flight entry for later callers.
    /// </summary>
    private static async Task JoinInFlightEnqueueAsync(
        int libraryId,
        Task inFlight,
        TimeSpan timeout,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        if (inFlight.IsCompleted)
        {
            ObserveInFlightFailure(inFlight, libraryId, logger);
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await inFlight.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning(
                "Timed out after {Timeout} waiting for an earlier abandoned grayscale routing recheck enqueue for library {LibraryId}; evicting the stale in-flight entry and continuing.",
                timeout,
                libraryId
            );
            ObserveInFlightFailure(inFlight, libraryId, logger);
        }
        catch (Exception ex)
        {
            _ = inFlight.Exception;
            logger.LogWarning(
                ex,
                "An earlier abandoned grayscale routing recheck enqueue for library {LibraryId} faulted; continuing with a fresh enqueue attempt.",
                libraryId
            );
        }
    }

    private static void ObserveInFlightFailure(Task inFlight, int libraryId, ILogger logger)
    {
        if (!inFlight.IsFaulted)
        {
            return;
        }

        logger.LogWarning(
            inFlight.Exception,
            "An earlier abandoned grayscale routing recheck enqueue for library {LibraryId} completed faulted without scheduling a recheck.",
            libraryId
        );
        _ = inFlight.Exception;
    }
}
