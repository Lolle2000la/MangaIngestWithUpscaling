namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Serialises the copy → mutate → publish sequence for one chapter archive inside the process, so
///     two rewrites of the same chapter cannot each publish a replacement that drops the other's
///     update.
/// </summary>
/// <remarks>
///     Keyed on the destination's full path so two spellings of one chapter share a gate, and the
///     entry is dropped once its last holder releases it. Every publish site that goes through
///     <see cref="AtomicFileReplacement" /> holds it; only in-process writers are covered, so a second
///     replica or an external tool still wins by last write.
/// </remarks>
public static class ChapterArchiveWriteGate
{
    private sealed class Entry
    {
        // Not disposed: a scope can outlive any owner that would, and SemaphoreSlim only needs
        // disposal when AvailableWaitHandle is used.
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        // Holders plus waiters; the entry is dropped from the dictionary when this reaches zero.
        public int References { get; set; }
    }

    private sealed class Scope(string key, Entry entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            entry.Semaphore.Release();
            Return(key, entry);
        }
    }

    // Never held across an await: it only guards the dictionary.
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Entry> Gates = new(StringComparer.Ordinal);

    /// <summary>
    ///     Whether a gate entry exists for <paramref name="destinationPath" />; tests use it to prove
    ///     the entry is dropped once its last holder releases it.
    /// </summary>
    internal static bool IsTracked(string destinationPath)
    {
        lock (Sync)
        {
            return Gates.ContainsKey(Path.GetFullPath(destinationPath));
        }
    }

    /// <summary>
    ///     Waits for exclusive use of <paramref name="destinationPath" />.
    /// </summary>
    /// <param name="cancellationToken">
    ///     Abandons the wait for a caller that is being cancelled; the returned scope is not tied to it.
    /// </param>
    public static async Task<IDisposable> AcquireAsync(
        string destinationPath,
        CancellationToken cancellationToken = default
    )
    {
        string key = Path.GetFullPath(destinationPath);
        Entry entry = Rent(key);
        bool acquired = false;
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            return new Scope(key, entry);
        }
        finally
        {
            if (!acquired)
            {
                Return(key, entry);
            }
        }
    }

    /// <summary>
    ///     Blocking variant for callers whose signature cannot become asynchronous. The wait is bounded
    ///     by another in-process rewrite of the same chapter.
    /// </summary>
    public static IDisposable Acquire(string destinationPath)
    {
        string key = Path.GetFullPath(destinationPath);
        Entry entry = Rent(key);
        bool acquired = false;
        try
        {
            entry.Semaphore.Wait();
            acquired = true;
            return new Scope(key, entry);
        }
        finally
        {
            if (!acquired)
            {
                Return(key, entry);
            }
        }
    }

    /// <summary>
    ///     Holders plus waiters for <paramref name="destinationPath" />, zero when untracked; tests wait
    ///     on it to know a second writer is queued.
    /// </summary>
    internal static int ReferencesFor(string destinationPath)
    {
        lock (Sync)
        {
            return Gates.TryGetValue(Path.GetFullPath(destinationPath), out Entry? entry)
                ? entry.References
                : 0;
        }
    }

    private static Entry Rent(string key)
    {
        lock (Sync)
        {
            if (!Gates.TryGetValue(key, out Entry? entry))
            {
                entry = new Entry();
                Gates.Add(key, entry);
            }

            entry.References++;
            return entry;
        }
    }

    private static void Return(string key, Entry entry)
    {
        lock (Sync)
        {
            if (--entry.References == 0)
            {
                Gates.Remove(key);
            }
        }
    }
}
