using System.Collections.Concurrent;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

/// <summary>
/// Serializes ingest sweeps per library for this process.
/// <see cref="MangaIngestWithUpscaling.Services.Background.PeriodicIngestWatcher" /> and the
/// <see cref="MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.ScanIngestTask" /> task queue both drive
/// <see cref="IngestProcessor" /> for the same library; without a shared gate their scans, placements
/// and graph saves can interleave. Every waiting sweep runs once the active one finishes — callers
/// are never coalesced or dropped, so files created during the active sweep are picked up by the
/// next one.
/// The gate is process-local state: only in-process callers cooperate, and multiple application
/// instances (or processes) do not serialize against each other. It is not reentrant: a sweep that
/// acquires the same library's gate again would wait on itself.
/// </summary>
internal static class LibraryIngestGate
{
    // One gate per library. The set of libraries is small and bounded, so entries stay for the
    // process lifetime rather than being removed while another waiter may still hold a reference.
    private static readonly ConcurrentDictionary<int, GateEntry> Gates = new();

    /// <summary>
    /// Acquires the library's ingest gate, waiting for any active sweep of the same library to
    /// finish. Cancellation while waiting throws <see cref="OperationCanceledException" /> without
    /// acquiring the gate; the returned lease releases it (idempotently) on dispose.
    /// </summary>
    internal static async Task<IDisposable> AcquireAsync(
        int libraryId,
        CancellationToken cancellationToken
    )
    {
        GateEntry entry = Gates.GetOrAdd(libraryId, static _ => new GateEntry());
        Interlocked.Increment(ref entry.Waiters);
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref entry.Waiters);
        }

        return new Lease(entry.Semaphore);
    }

    /// <summary>
    /// Number of callers currently waiting to enter the gate for <paramref name="libraryId" />
    /// (excluding any caller that already holds it). Test seam.
    /// </summary>
    internal static int WaiterCountFor(int libraryId) =>
        Gates.TryGetValue(libraryId, out GateEntry? entry) ? Volatile.Read(ref entry.Waiters) : 0;

    private sealed class GateEntry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Waiters;
    }

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
