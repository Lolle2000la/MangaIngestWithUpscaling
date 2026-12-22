namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     The single owner of library gate semaphores, gate-entry reference counts and monotonic
///     per-gate-key mutation generations. <see cref="LibraryArchiveMutationGate" /> and
///     <see cref="LibraryMutationBatch" /> are thin facades over this coordinator; no parallel state
///     is kept anywhere else.
/// </summary>
/// <remarks>
///     <para>
///         The <see cref="Sync" /> lock only guards the dictionaries and the references-changed
///         signal and is never held across filesystem resolution, semaphore waits, logging or
///         callbacks. Gate keys must arrive pre-resolved (as <see cref="LibraryRootSet.GateKeys" />,
///         already sorted case-insensitively) so concurrent callers cannot deadlock.
///     </para>
/// </remarks>
public static class LibraryMutationCoordinator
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

    // Never held across an await: it only guards the dictionaries.
    private static readonly object Sync = new();

    private static readonly Dictionary<string, Entry> Gates = new(StringComparer.OrdinalIgnoreCase);

    // Test/diagnostic signal so tests can await a queued waiter deterministically instead of
    // sleeping. Replaced under Sync whenever a gate entry's reference count changes.
    private static TaskCompletionSource _referencesChanged = CreateReferencesChangedSignal();

    // Monotonic per-gate-key mutation generations guarded by Sync. Kept separately from Gates so a
    // generation survives after the last holder releases a gate entry. Publishing a root set
    // increments each distinct gate key once, keeping unrelated libraries independent.
    private static readonly Dictionary<string, long> Generations = new(
        StringComparer.OrdinalIgnoreCase
    );

    private static long _publishOperationCount;
    private static long _stampCaptureCount;

    /// <summary>Number of non-empty publish operations completed by <see cref="Publish" />.</summary>
    internal static long PublishOperationCount => Interlocked.Read(ref _publishOperationCount);

    /// <summary>Number of stamps captured by <see cref="CaptureStamp" />.</summary>
    internal static long StampCaptureCount => Interlocked.Read(ref _stampCaptureCount);

    /// <summary>
    ///     Resolves <paramref name="libraryRoots" /> into a root set, resolving each distinct valid
    ///     root's gate keys exactly once.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="libraryRoots" /> is null.
    /// </exception>
    public static LibraryRootSet ResolveRoots(IEnumerable<string?> libraryRoots) =>
        LibraryRootSet.Create(libraryRoots);

    /// <summary>
    ///     Captures an immutable stamp materialising an entry for every resolved gate key of
    ///     <paramref name="rootSet" /> (current generation, or 0 when absent) under one lock. An
    ///     empty root set yields <see cref="LibraryMutationStamp.Empty" />.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="rootSet" /> is null.
    /// </exception>
    public static LibraryMutationStamp CaptureStamp(LibraryRootSet rootSet)
    {
        ArgumentNullException.ThrowIfNull(rootSet);

        if (rootSet.IsEmpty)
        {
            return LibraryMutationStamp.Empty;
        }

        var generations = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        lock (Sync)
        {
            foreach (string key in rootSet.GateKeys)
            {
                Generations.TryGetValue(key, out long generation);
                generations[key] = generation;
            }
        }

        Interlocked.Increment(ref _stampCaptureCount);
        return LibraryMutationStamp.Create(rootSet, generations);
    }

    /// <summary>
    ///     Resolves <paramref name="libraryRoots" /> once and captures their stamp; see
    ///     <see cref="CaptureStamp(LibraryRootSet)" />.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="libraryRoots" /> is null.
    /// </exception>
    public static LibraryMutationStamp CaptureStamp(IEnumerable<string?> libraryRoots) =>
        CaptureStamp(LibraryRootSet.Create(libraryRoots));

    /// <summary>
    ///     Marks every distinct gate key of <paramref name="rootSet" /> as having completed a
    ///     library-wide mutation epoch, incrementing each generation once under one lock so readers
    ///     observe the whole root set advancing together. An empty root set is a no-op.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="rootSet" /> is null.
    /// </exception>
    public static void Publish(LibraryRootSet rootSet)
    {
        ArgumentNullException.ThrowIfNull(rootSet);

        if (rootSet.IsEmpty)
        {
            return;
        }

        lock (Sync)
        {
            foreach (string key in rootSet.GateKeys)
            {
                Generations.TryGetValue(key, out long generation);
                Generations[key] = unchecked(generation + 1);
            }
        }

        Interlocked.Increment(ref _publishOperationCount);
    }

    /// <summary>
    ///     Waits for exclusive use of every gate key in <paramref name="rootSet" />, releasing every
    ///     already-acquired key in reverse on cancellation or failure.
    /// </summary>
    internal static async Task<LibraryArchiveMutationLease> AcquireAsync(
        LibraryRootSet rootSet,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(rootSet);

        IReadOnlyList<string> keys = rootSet.GateKeys;
        if (keys.Count == 0)
        {
            return new LibraryArchiveMutationLease(NoOpScope.Instance);
        }

        var acquired = new List<(string Key, Entry Entry)>(keys.Count);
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
            ReleaseAcquired(acquired);
            throw;
        }
    }

    /// <summary>
    ///     Blocking variant of <see cref="AcquireAsync(LibraryRootSet, CancellationToken)" />. Its
    ///     wait is bounded by other in-process mutations holding the same gate keys.
    /// </summary>
    internal static LibraryArchiveMutationLease Acquire(LibraryRootSet rootSet)
    {
        ArgumentNullException.ThrowIfNull(rootSet);

        IReadOnlyList<string> keys = rootSet.GateKeys;
        if (keys.Count == 0)
        {
            return new LibraryArchiveMutationLease(NoOpScope.Instance);
        }

        var acquired = new List<(string Key, Entry Entry)>(keys.Count);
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
            ReleaseAcquired(acquired);
            throw;
        }
    }

    /// <summary>
    ///     Non-blocking variant of <see cref="Acquire(LibraryRootSet)" />: attempts every gate key
    ///     with <c>Wait(0)</c>. Returns null when any key is busy, after releasing every partially
    ///     acquired key in reverse. An empty root set yields an empty lease.
    /// </summary>
    internal static LibraryArchiveMutationLease? TryAcquire(LibraryRootSet rootSet)
    {
        ArgumentNullException.ThrowIfNull(rootSet);

        IReadOnlyList<string> keys = rootSet.GateKeys;
        if (keys.Count == 0)
        {
            return new LibraryArchiveMutationLease(NoOpScope.Instance);
        }

        var acquired = new List<(string Key, Entry Entry)>(keys.Count);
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

    private static TaskCompletionSource CreateReferencesChangedSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void SignalReferencesChangedLocked()
    {
        TaskCompletionSource previous = _referencesChanged;
        _referencesChanged = CreateReferencesChangedSignal();
        previous.TrySetResult();
    }

    /// <summary>
    ///     The highest reference count among <paramref name="keys" />, zero when untracked. Caller
    ///     must not hold <see cref="Sync" />.
    /// </summary>
    internal static int ReferencesForKeys(IReadOnlyList<string> keys)
    {
        lock (Sync)
        {
            return ReferencesForKeysLocked(keys);
        }
    }

    private static int ReferencesForKeysLocked(IReadOnlyList<string> keys)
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

    /// <summary>
    ///     Whether any gate key in <paramref name="keys" /> currently has a tracked entry.
    /// </summary>
    internal static bool AnyTracked(IReadOnlyList<string> keys)
    {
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
    ///     Waits until the highest gate reference count among <paramref name="keys" /> is at least
    ///     <paramref name="expected" />. Tests use this to observe a queued waiter without timing
    ///     sleeps.
    /// </summary>
    internal static async Task WaitForKeysReferencesAtLeastAsync(
        IReadOnlyList<string> keys,
        int expected,
        CancellationToken cancellationToken = default
    )
    {
        while (true)
        {
            Task signal;
            lock (Sync)
            {
                if (ReferencesForKeysLocked(keys) >= expected)
                {
                    return;
                }

                signal = _referencesChanged.Task;
            }

            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    ///     Whether every pair in <paramref name="generations" /> matches the coordinator's current
    ///     generation (a missing key counts as 0). Scans all pairs under one
    ///     <see cref="Sync" /> lock; <paramref name="versionChanged" /> reports whether any pair
    ///     differed.
    /// </summary>
    internal static bool AreGenerationsCurrent(
        IReadOnlyDictionary<string, long> generations,
        out bool versionChanged
    )
    {
        ArgumentNullException.ThrowIfNull(generations);

        versionChanged = false;
        lock (Sync)
        {
            foreach (KeyValuePair<string, long> pair in generations)
            {
                Generations.TryGetValue(pair.Key, out long current);
                if (current != pair.Value)
                {
                    versionChanged = true;
                }
            }
        }

        return !versionChanged;
    }

    /// <summary>
    ///     Whether <paramref name="generations" /> contains an entry for every gate key derived from
    ///     <paramref name="requiredRoots" />. No lock and no filesystem probes.
    /// </summary>
    internal static bool CoversGenerations(
        IReadOnlyDictionary<string, long> generations,
        LibraryRootSet requiredRoots
    )
    {
        ArgumentNullException.ThrowIfNull(generations);
        ArgumentNullException.ThrowIfNull(requiredRoots);

        foreach (string key in requiredRoots.GateKeys)
        {
            if (!generations.ContainsKey(key))
            {
                return false;
            }
        }

        return true;
    }
}
