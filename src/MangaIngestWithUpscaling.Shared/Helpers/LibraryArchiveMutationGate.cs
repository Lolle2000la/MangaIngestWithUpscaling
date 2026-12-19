namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Exclusive ownership of one or more library roots acquired through
///     <see cref="LibraryArchiveMutationGate" />. Disposing releases every acquired gate key in
///     reverse acquisition order; disposal is idempotent and asynchronous disposal completes
///     synchronously.
/// </summary>
public sealed class LibraryArchiveMutationLease : IDisposable, IAsyncDisposable
{
    private readonly IDisposable _scope;
    private int _disposed;

    internal LibraryArchiveMutationLease(IDisposable scope)
    {
        _scope = scope;
    }

    /// <summary>Releases every gate key held by this lease, once.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _scope.Dispose();
    }

    /// <summary>Releases every gate key held by this lease, once.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
///     Serialises mutations that can change the set of original archives under a library root
///     against other in-process writers that can change the same root's graph, such as an integrity
///     sweep reloading an epoch index.
/// </summary>
/// <remarks>
///     <para>
///         Gate keys come from <see cref="PhysicalPathResolver.GetGateKeys" /> for every non-empty
///         library root, so a root and a symlinked spelling of it share the same gate. Keys are
///         deduplicated and acquired in case-insensitive sorted order so concurrent callers passing
///         overlapping roots in opposite order cannot deadlock. Empty or invalid roots are ignored;
///         an acquire with no valid roots returns an empty lease.
///     </para>
///     <para>
///         The gate is not reentrant. It deliberately has no <see cref="AsyncLocal{T}" /> permit:
///         a caller that already holds a library lease must not acquire that same library again
///         (directly or through a nested call) and should pass the held-gate entry point instead.
///         Only in-process writers that cooperate through this gate are serialised; external
///         writers can still race the filesystem.
///     </para>
/// </remarks>
public static class LibraryArchiveMutationGate
{
    private sealed class Entry
    {
        // Not disposed: a waiting or releasing holder can outlive any owner that would dispose it,
        // and SemaphoreSlim only needs disposal when AvailableWaitHandle is used.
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

    private static readonly Dictionary<string, Entry> Gates = new(StringComparer.OrdinalIgnoreCase);

    // Test/diagnostic signal so tests can await a queued waiter deterministically instead of
    // sleeping. Replaced under Sync whenever a gate entry's reference count changes.
    private static TaskCompletionSource _referencesChanged = CreateReferencesChangedSignal();

    // Monotonic per-gate-key mutation versions guarded by Sync. Kept separately from Gates so a
    // version survives after the last holder releases a gate entry. Marking roots increments each
    // distinct normalized gate key once, keeping unrelated libraries independent.
    private static readonly Dictionary<string, long> Versions = new(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>
    ///     Waits for exclusive use of every valid library root in <paramref name="libraryRoots" />.
    ///     Null, whitespace and invalid roots are skipped. Gate keys are deduplicated and acquired
    ///     in case-insensitive sorted order; on cancellation or failure every already-acquired key
    ///     is released in reverse before the exception propagates.
    /// </summary>
    public static async Task<LibraryArchiveMutationLease> AcquireAsync(
        IEnumerable<string?> libraryRoots,
        CancellationToken cancellationToken = default
    )
    {
        string[] keys = GetSortedKeys(libraryRoots);
        if (keys.Length == 0)
        {
            return new LibraryArchiveMutationLease(NoOpScope.Instance);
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

            return new LibraryArchiveMutationLease(new Scope(acquired.ToArray()));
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
    ///     Blocking variant of <see cref="AcquireAsync" />. Its wait is bounded by other in-process
    ///     mutations holding the same library roots.
    /// </summary>
    public static LibraryArchiveMutationLease Acquire(IEnumerable<string?> libraryRoots)
    {
        string[] keys = GetSortedKeys(libraryRoots);
        if (keys.Length == 0)
        {
            return new LibraryArchiveMutationLease(NoOpScope.Instance);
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

            return new LibraryArchiveMutationLease(new Scope(acquired.ToArray()));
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
    ///     Non-blocking variant of <see cref="Acquire" />: attempts to acquire every valid library
    ///     root immediately with <c>Wait(0)</c>. If any key is busy (or acquisition fails), every
    ///     already-acquired key is released in reverse and null is returned. Returns an empty lease
    ///     when there are no valid roots.
    /// </summary>
    public static LibraryArchiveMutationLease? TryAcquire(IEnumerable<string?> libraryRoots)
    {
        string[] keys = GetSortedKeys(libraryRoots);
        if (keys.Length == 0)
        {
            return new LibraryArchiveMutationLease(NoOpScope.Instance);
        }

        var acquired = new List<(string Key, Entry Entry)>(keys.Length);
        foreach (string key in keys)
        {
            Entry entry = Rent(key);
            bool taken;
            try
            {
                taken = entry.Semaphore.Wait(0);
            }
            catch
            {
                Return(key, entry);
                ReleaseAcquired(acquired);
                return null;
            }

            if (!taken)
            {
                Return(key, entry);
                ReleaseAcquired(acquired);
                return null;
            }

            acquired.Add((key, entry));
        }

        return new LibraryArchiveMutationLease(new Scope(acquired.ToArray()));
    }

    private static void ReleaseAcquired(List<(string Key, Entry Entry)> acquired)
    {
        for (int i = acquired.Count - 1; i >= 0; i--)
        {
            acquired[i].Entry.Semaphore.Release();
            Return(acquired[i].Key, acquired[i].Entry);
        }
    }

    /// <summary>
    ///     Acquires a <see cref="LibraryMutationBatch" /> for every valid library root in
    ///     <paramref name="libraryRoots" />, waiting when another mutation holds a root.
    /// </summary>
    public static async Task<LibraryMutationBatch> AcquireBatchAsync(
        IEnumerable<string?> libraryRoots,
        CancellationToken cancellationToken = default
    )
    {
        string?[] roots = libraryRoots.ToArray();
        LibraryArchiveMutationLease lease = await AcquireAsync(roots, cancellationToken)
            .ConfigureAwait(false);
        return new LibraryMutationBatch(roots, lease);
    }

    /// <summary>Blocking batch acquisition, symmetrical with <see cref="AcquireBatchAsync" />.</summary>
    public static LibraryMutationBatch AcquireBatch(IEnumerable<string?> libraryRoots)
    {
        string?[] roots = libraryRoots.ToArray();
        LibraryArchiveMutationLease lease = Acquire(roots);
        return new LibraryMutationBatch(roots, lease);
    }

    /// <summary>
    ///     Non-blocking batch acquisition. Returns null when any required library root is busy,
    ///     releasing every partially acquired key first.
    /// </summary>
    public static LibraryMutationBatch? TryAcquireBatch(IEnumerable<string?> libraryRoots)
    {
        string?[] roots = libraryRoots.ToArray();
        LibraryArchiveMutationLease? lease = TryAcquire(roots);
        return lease is null ? null : new LibraryMutationBatch(roots, lease);
    }

    /// <summary>
    ///     Returns a deterministic combined mutation version for the normalized gate keys derived
    ///     from <paramref name="libraryRoots" /> (sum of per-key monotonic versions in sorted key
    ///     order), or zero when no valid root is supplied. Unrelated libraries have independent
    ///     versions.
    /// </summary>
    public static long GetMutationVersion(IEnumerable<string?> libraryRoots)
    {
        string[] keys = GetSortedKeys(libraryRoots);
        if (keys.Length == 0)
        {
            return 0;
        }

        long combined = 0;
        lock (Sync)
        {
            foreach (string key in keys)
            {
                if (Versions.TryGetValue(key, out long version))
                {
                    combined = unchecked(combined + version);
                }
            }
        }

        return combined;
    }

    /// <summary>
    ///     Marks the library roots in <paramref name="libraryRoots" /> as having completed a
    ///     library-wide mutation epoch, incrementing each distinct derived gate key's monotonic
    ///     version once. Null/empty/invalid roots are a no-op.
    /// </summary>
    public static void MarkLibraryMutated(IEnumerable<string?>? libraryRoots = null)
    {
        if (libraryRoots is null)
        {
            return;
        }

        string[] keys = GetSortedKeys(libraryRoots);
        if (keys.Length == 0)
        {
            return;
        }

        lock (Sync)
        {
            foreach (string key in keys)
            {
                Versions.TryGetValue(key, out long version);
                Versions[key] = unchecked(version + 1);
            }
        }
    }

    /// <summary>
    ///     Returns an immutable snapshot of the current per-key versions for every valid gate key
    ///     derived from <paramref name="libraryRoots" /> (including lexical and resolved keys from
    ///     <see cref="PhysicalPathResolver.GetGateKeys" />); invalid roots are omitted.
    /// </summary>
    public static IReadOnlyDictionary<string, long> GetMutationVersions(
        IEnumerable<string?> libraryRoots
    )
    {
        string[] keys = GetSortedKeys(libraryRoots);
        var snapshot = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (keys.Length == 0)
        {
            return new System.Collections.ObjectModel.ReadOnlyDictionary<string, long>(snapshot);
        }

        lock (Sync)
        {
            foreach (string key in keys)
            {
                Versions.TryGetValue(key, out long version);
                snapshot[key] = version;
            }
        }

        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, long>(snapshot);
    }

    /// <summary>
    ///     Whether any key in a captured version map has a different current version. An empty map
    ///     (unversioned snapshot) is unchanged.
    /// </summary>
    public static bool HasMutationVersionChanged(IReadOnlyDictionary<string, long> capturedVersions)
    {
        ArgumentNullException.ThrowIfNull(capturedVersions);
        if (capturedVersions.Count == 0)
        {
            return false;
        }

        lock (Sync)
        {
            foreach (KeyValuePair<string, long> pair in capturedVersions)
            {
                Versions.TryGetValue(pair.Key, out long current);
                if (current != pair.Value)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether <paramref name="capturedVersions" /> contains an entry for every gate key derived
    ///     from every valid root in <paramref name="libraryRoots" />. A snapshot that does not cover
    ///     the required roots cannot detect a completed mutation on them.
    /// </summary>
    public static bool MutationVersionsCoverRoots(
        IReadOnlyDictionary<string, long> capturedVersions,
        IEnumerable<string?> libraryRoots
    )
    {
        ArgumentNullException.ThrowIfNull(capturedVersions);
        ArgumentNullException.ThrowIfNull(libraryRoots);

        string[] keys = GetSortedKeys(libraryRoots);
        if (keys.Length == 0)
        {
            return true;
        }

        foreach (string key in keys)
        {
            if (!capturedVersions.ContainsKey(key))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Waits until the gate reference count for <paramref name="libraryRoot" /> is at least
    ///     <paramref name="expected" />. Tests use this to observe a queued waiter without timing
    ///     sleeps.
    /// </summary>
    internal static async Task WaitForReferencesAtLeastAsync(
        string? libraryRoot,
        int expected,
        CancellationToken cancellationToken = default
    )
    {
        while (true)
        {
            Task signal;
            lock (Sync)
            {
                if (ReferencesFor(libraryRoot) >= expected)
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

    /// <summary>
    ///     Whether any gate key derived from <paramref name="libraryRoot" /> currently has a tracked
    ///     entry. Tests use it to prove the entry is dropped once its last holder releases it.
    /// </summary>
    internal static bool IsTracked(string? libraryRoot)
    {
        IReadOnlyList<string> keys = GetGateKeys(libraryRoot);
        if (keys.Count == 0)
        {
            return false;
        }

        lock (Sync)
        {
            foreach (string key in keys)
            {
                if (Gates.ContainsKey(key))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    ///     The highest reference count among the gate keys of <paramref name="libraryRoot" />, zero
    ///     when untracked. Tests use it to observe queued waiters.
    /// </summary>
    internal static int ReferencesFor(string? libraryRoot)
    {
        IReadOnlyList<string> keys = GetGateKeys(libraryRoot);
        if (keys.Count == 0)
        {
            return 0;
        }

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

            return references;
        }
    }

    internal static IReadOnlyCollection<string> GetGateKeysForRoots(
        IEnumerable<string?> libraryRoots
    ) => GetSortedKeys(libraryRoots);

    private static string[] GetSortedKeys(IEnumerable<string?> libraryRoots)
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in libraryRoots)
        {
            foreach (string key in GetGateKeys(root))
            {
                keys.Add(key);
            }
        }

        if (keys.Count == 0)
        {
            return [];
        }

        string[] sorted = new string[keys.Count];
        keys.CopyTo(sorted);
        Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
        return sorted;
    }

    private static IReadOnlyList<string> GetGateKeys(string? libraryRoot)
    {
        if (
            string.IsNullOrWhiteSpace(libraryRoot)
            || !PhysicalPathResolver.TryNormalizeFullPath(libraryRoot, out _)
        )
        {
            return [];
        }

        try
        {
            return PhysicalPathResolver.GetGateKeys(libraryRoot);
        }
        catch (ArgumentException)
        {
            // An invalid root cannot identify a real library, so it never participates in a gate.
            return [];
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
