namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Serialises the copy → mutate → publish sequence for one chapter archive inside the process, so
///     two rewrites of the same chapter cannot each publish a replacement that drops the other's
///     update.
/// </summary>
/// <remarks>
///     <para>
///         Keyed on both the destination's normalised full path and, when symlink resolution succeeds,
///         its resolved physical path, so two spellings of one chapter share a gate (a symlinked
///         directory root or a symlinked file alias cannot be used to bypass it). Gate keys are
///         matched case-insensitively (<see cref="StringComparer.OrdinalIgnoreCase" />) so a
///         case-variant spelling shares the gate on case-insensitive filesystems; on a
///         case-sensitive filesystem that conservatively serialises distinct names differing only by
///         case without treating them as the same file. Every entry is dropped once its last holder
///         releases it. Every publish site that goes through <see cref="AtomicFileReplacement" />
///         holds it; only in-process writers are covered, so a second replica or an external tool
///         still wins by last write.
///     </para>
///     <para>
///         Multi-path acquisition dedupes and sorts keys case-insensitively, so two callers acquiring
///         opposite orders (including case-variant spellings of the same paths) cannot deadlock.
///         Nesting inside a boundary that already owns the gate uses an explicit
///         <see cref="ArchiveMutationPermit" /> rather than ambient reentrancy.
///     </para>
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

    private sealed class Scope((string Key, Entry Entry)[] acquired) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            // Reverse of acquisition order keeps the release symmetric with the sorted acquire.
            for (int i = acquired.Length - 1; i >= 0; i--)
            {
                acquired[i].Entry.Semaphore.Release();
                Return(acquired[i].Key, acquired[i].Entry);
            }
        }
    }

    private sealed class NoOpScope : IDisposable
    {
        public static readonly NoOpScope Instance = new();

        public void Dispose() { }
    }

    // Never held across an await: it only guards the dictionary.
    private static readonly object Sync = new();

    // Case-insensitive so case-variant spellings share one gate on Windows/macOS and conservatively
    // serialise names differing only by case elsewhere.
    private static readonly Dictionary<string, Entry> Gates = new(StringComparer.OrdinalIgnoreCase);

    // Test/diagnostic signal so tests can await a queued waiter deterministically instead of
    // sleeping. Replaced under Sync whenever a gate entry's reference count changes.
    private static TaskCompletionSource _referencesChanged = CreateReferencesChangedSignal();

    /// <summary>
    ///     Whether a gate entry exists for the lexical key of <paramref name="destinationPath" />
    ///     (matched case-insensitively, like every gate key); tests use it to prove the entry is
    ///     dropped once its last holder releases it.
    /// </summary>
    internal static bool IsTracked(string destinationPath)
    {
        if (!PhysicalPathResolver.TryNormalizeFullPath(destinationPath, out string key))
        {
            return false;
        }

        lock (Sync)
        {
            return Gates.ContainsKey(key);
        }
    }

    /// <summary>
    ///     Waits for exclusive use of <paramref name="destinationPath" />. If the current
    ///     <see cref="ArchiveMutationPermit" /> is active and covers every path, returns a no-op scope
    ///     without waiting on or releasing any semaphore.
    /// </summary>
    /// <param name="cancellationToken">
    ///     Abandons the wait for a caller that is being cancelled; the returned scope is not tied to it.
    /// </param>
    public static Task<IDisposable> AcquireAsync(
        string destinationPath,
        CancellationToken cancellationToken = default
    ) => AcquireAsync([destinationPath], cancellationToken);

    /// <summary>
    ///     Waits for exclusive use of every path in <paramref name="paths" />. Gate keys are deduped
    ///     and acquired in case-insensitive sorted order, so concurrent callers passing the same paths
    ///     (or case-variant spellings of them) in opposite order cannot deadlock. On cancellation or
    ///     failure every already-acquired key is released in reverse before the exception propagates.
    /// </summary>
    public static async Task<IDisposable> AcquireAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (IsCoveredByCurrentPermit(paths))
        {
            return NoOpScope.Instance;
        }

        return await AcquireExclusiveAsync(paths, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Acquires the real gate for <paramref name="paths" /> while ignoring any current
    ///     <see cref="ArchiveMutationPermit" />. A boundary calls this first, then establishes a
    ///     permit with <see cref="ArchiveMutationPermit.CreateScope" /> for the paths it now owns, so
    ///     nested metadata writers that touch only those paths can skip re-acquisition instead of
    ///     deadlocking.
    /// </summary>
    public static async Task<IDisposable> AcquireExclusiveAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(paths);
        string[] keys = GetSortedKeys(paths);
        if (keys.Length == 0)
        {
            return NoOpScope.Instance;
        }

        var acquired = new List<(string Key, Entry Entry)>(keys.Length);
        try
        {
            foreach (string key in keys)
            {
                Entry entry = Rent(key);
                bool waited = false;
                try
                {
                    await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    waited = true;
                }
                finally
                {
                    if (!waited)
                    {
                        Return(key, entry);
                    }
                }

                acquired.Add((key, entry));
            }

            return new Scope(acquired.ToArray());
        }
        catch
        {
            for (int i = acquired.Count - 1; i >= 0; i--)
            {
                acquired[i].Entry.Semaphore.Release();
                Return(acquired[i].Key, acquired[i].Entry);
            }

            throw;
        }
    }

    /// <summary>
    ///     Acquires the real gate for every path of <paramref name="paths" /> that the current
    ///     <see cref="ArchiveMutationPermit" /> does not already cover. A nested operation whose
    ///     caller already owns the real gate for a covered path (for example a base-in-place revert
    ///     restoring a part onto the very path its own gate is held on) must not wait on the gate it
    ///     already holds; every uncovered path is still acquired exclusively in the same sorted,
    ///     deduped order as <see cref="AcquireExclusiveAsync" />, so unrelated writers serialise
    ///     against it unchanged.
    /// </summary>
    public static Task<IDisposable> AcquireUncoveredAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(paths);
        var uncovered = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            if (!ArchiveMutationPermit.IsCoveredByActivePermit(path))
            {
                uncovered.Add(path);
            }
        }

        return uncovered.Count == 0
            ? Task.FromResult<IDisposable>(NoOpScope.Instance)
            : AcquireExclusiveAsync(uncovered, cancellationToken);
    }

    /// <summary>
    ///     Blocking variant for callers whose signature cannot become asynchronous. The wait is bounded
    ///     by another in-process rewrite of the same chapter.
    /// </summary>
    public static IDisposable Acquire(string destinationPath) => Acquire([destinationPath]);

    /// <summary>
    ///     Blocking multi-path variant; same case-insensitive key dedupe and sorting plus permit
    ///     behaviour as <see cref="AcquireAsync(IReadOnlyCollection{string}, CancellationToken)" />.
    /// </summary>
    public static IDisposable Acquire(IReadOnlyCollection<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (IsCoveredByCurrentPermit(paths))
        {
            return NoOpScope.Instance;
        }

        string[] keys = GetSortedKeys(paths);
        if (keys.Length == 0)
        {
            return NoOpScope.Instance;
        }

        var acquired = new List<(string Key, Entry Entry)>(keys.Length);
        try
        {
            foreach (string key in keys)
            {
                Entry entry = Rent(key);
                try
                {
                    entry.Semaphore.Wait();
                }
                catch
                {
                    Return(key, entry);
                    throw;
                }

                acquired.Add((key, entry));
            }

            return new Scope(acquired.ToArray());
        }
        catch
        {
            for (int i = acquired.Count - 1; i >= 0; i--)
            {
                acquired[i].Entry.Semaphore.Release();
                Return(acquired[i].Key, acquired[i].Entry);
            }

            throw;
        }
    }

    /// <summary>
    ///     Holders plus waiters for the lexical key of <paramref name="destinationPath" />
    ///     (matched case-insensitively), zero when untracked; tests wait on it to know a second writer
    ///     is queued.
    /// </summary>
    internal static int ReferencesFor(string destinationPath)
    {
        if (!PhysicalPathResolver.TryNormalizeFullPath(destinationPath, out string key))
        {
            return 0;
        }

        lock (Sync)
        {
            return Gates.TryGetValue(key, out Entry? entry) ? entry.References : 0;
        }
    }

    /// <summary>
    ///     Waits until any of <paramref name="paths" /> has at least
    ///     <paramref name="expected" /> gate references (holders plus waiters). Tests use this to
    ///     observe a queued waiter without timing sleeps.
    /// </summary>
    internal static async Task WaitForReferencesAtLeastAsync(
        IReadOnlyCollection<string> paths,
        int expected,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(paths);
        string[] keys = GetSortedKeys(paths);
        while (true)
        {
            Task signal;
            lock (Sync)
            {
                int references = 0;
                foreach (string key in keys)
                {
                    if (Gates.TryGetValue(key, out Entry? entry) && entry.References > references)
                    {
                        references = entry.References;
                    }
                }

                if (references >= expected)
                {
                    return;
                }

                signal = _referencesChanged.Task;
            }

            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static TaskCompletionSource CreateReferencesChangedSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void SignalReferencesChangedLocked()
    {
        TaskCompletionSource previous = _referencesChanged;
        _referencesChanged = CreateReferencesChangedSignal();
        previous.TrySetResult();
    }

    private static bool IsCoveredByCurrentPermit(IReadOnlyCollection<string> paths)
    {
        ArchiveMutationPermit? permit = ArchiveMutationPermit.Current;
        if (permit is null || !permit.Active)
        {
            return false;
        }

        foreach (string path in paths)
        {
            if (!permit.Covers(path))
            {
                return false;
            }
        }

        return true;
    }

    private static string[] GetSortedKeys(IReadOnlyCollection<string> paths)
    {
        // Case-insensitive dedupe is load-bearing twice over: case-variant spellings of one path must
        // share a gate, and two keys that match the same gate entry must not be rented twice in one
        // acquire (an Entry has a single semaphore, so waiting on it twice would self-deadlock).
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            foreach (string key in PhysicalPathResolver.GetGateKeys(path))
            {
                keys.Add(key);
            }
        }

        string[] sorted = new string[keys.Count];
        keys.CopyTo(sorted);
        // OrdinalIgnoreCase gives the same relative order for any casing of two distinct keys, so
        // callers using case-variant spellings still acquire in one global order.
        Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
        return sorted;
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
            SignalReferencesChangedLocked();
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

            SignalReferencesChangedLocked();
        }
    }
}
