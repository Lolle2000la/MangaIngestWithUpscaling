namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Declares which generation counters a mutation batch advances on publication.
///     <see cref="OriginalArchivePaths" /> is the fail-closed default and advances both
///     <c>Generations</c> and <c>OriginalPathGenerations</c>. <see cref="NonOriginalOnly" /> is
///     strictly for mutations that cannot affect any original archive path, series title, chapter
///     row path or library root mapping (for example writing strictly under
///     <c>UpscaledLibraryPath</c> or updating only <c>IsUpscaled</c>/<c>UpscalerProfileId</c>).
/// </summary>
public enum LibraryMutationScope
{
    OriginalArchivePaths = 0,
    NonOriginalOnly = 1,
}

/// <summary>
///     The single owner of library gate reader/writer state, gate-entry reference counts and
///     monotonic per-gate-key mutation generations. <see cref="LibraryArchiveMutationGate" /> and
///     <see cref="LibraryMutationBatch" /> are thin facades over this coordinator; no parallel state
///     is kept anywhere else. Each gate key supports shared readers and one exclusive writer with a
///     FIFO waiter queue; references count holders plus queued waiters and the entry is dropped when
///     the count reaches zero.
/// </summary>
/// <remarks>
///     <para>
///         The <see cref="Sync" /> lock guards the gate entries (reader/writer counts and queued
///         waiters), the dictionaries and the references-changed signal and is never held across
///         filesystem resolution, waiter awaits, logging or callbacks. Gate keys must arrive
///         pre-resolved (as <see cref="LibraryRootSet.GateKeys" />, already sorted case-insensitively)
///         so concurrent callers cannot deadlock.
///     </para>
/// </remarks>
public static class LibraryMutationCoordinator
{
    private enum WaiterKind
    {
        Reader,
        Writer,
    }

    private enum WaiterState
    {
        Waiting,
        Granted,
        Cancelled,
    }

    private sealed class Waiter(
        string key,
        Entry entry,
        WaiterKind kind,
        CancellationToken cancellationToken
    )
    {
        public string Key { get; } = key;
        public Entry Entry { get; } = entry;
        public WaiterKind Kind { get; } = kind;
        public CancellationToken CancellationToken { get; } = cancellationToken;

        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinkedListNode<Waiter>? Node { get; set; }
        public WaiterState State { get; set; }
    }

    private sealed class Entry
    {
        // Holders plus queued waiters; the entry is dropped from the dictionary when this reaches zero.
        public int References { get; set; }
        public int ActiveReaders { get; set; }
        public bool WriterActive { get; set; }
        public LinkedList<Waiter> Waiters { get; } = new();
    }

    private readonly record struct HeldKey(string Key, Entry Entry, bool IsReader);

    private sealed class Scope(HeldKey[] acquired) : IDisposable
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
                ReleaseKey(acquired[i].Key, acquired[i].Entry, acquired[i].IsReader);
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

    /// <summary>
    ///     Test-only hook invoked on a granted waiter's continuation after it resumes and before the
    ///     post-grant cancellation check, so a test can deterministically cancel a waiter that was
    ///     granted while it was cancelling. Receives the gate key. Cleared in the test's finally;
    ///     null in production.
    /// </summary>
    internal static Action<string>? WaiterGrantedResumedForTests { get; set; }

    // Monotonic per-gate-key mutation generations guarded by Sync. Kept separately from Gates so a
    // generation survives after the last holder releases a gate entry. Publishing a root set
    // increments each distinct gate key once, keeping unrelated libraries independent.
    // Generations advances on every publication; OriginalPathGenerations advances only when a
    // publication has scope OriginalArchivePaths so non-original writes do not invalidate
    // OriginalArchiveIndex snapshots.
    private static readonly Dictionary<string, long> Generations = new(
        StringComparer.OrdinalIgnoreCase
    );

    private static readonly Dictionary<string, long> OriginalPathGenerations = new(
        StringComparer.OrdinalIgnoreCase
    );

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
        var originalPathGenerations = new Dictionary<string, long>(
            StringComparer.OrdinalIgnoreCase
        );
        lock (Sync)
        {
            foreach (string key in rootSet.GateKeys)
            {
                Generations.TryGetValue(key, out long generation);
                generations[key] = generation;
                OriginalPathGenerations.TryGetValue(key, out long originalGeneration);
                originalPathGenerations[key] = originalGeneration;
            }
        }

        return LibraryMutationStamp.Create(rootSet, generations, originalPathGenerations);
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
    ///     library-wide mutation epoch, incrementing both <c>Generations</c> and
    ///     <c>OriginalPathGenerations</c> once under one lock so readers observe the whole root set
    ///     advancing together. An empty root set is a no-op.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="rootSet" /> is null.
    /// </exception>
    public static void Publish(LibraryRootSet rootSet) =>
        Publish(rootSet, LibraryMutationScope.OriginalArchivePaths);

    /// <summary>
    ///     Marks every distinct gate key of <paramref name="rootSet" /> as having completed a
    ///     mutation with <paramref name="scope" />. <c>Generations</c> always advances;
    ///     <c>OriginalPathGenerations</c> advances only when <paramref name="scope" /> is
    ///     <see cref="LibraryMutationScope.OriginalArchivePaths" />. An empty root set is a no-op.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="rootSet" /> is null.
    /// </exception>
    public static void Publish(LibraryRootSet rootSet, LibraryMutationScope scope)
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
                if (scope == LibraryMutationScope.OriginalArchivePaths)
                {
                    OriginalPathGenerations.TryGetValue(key, out long originalGeneration);
                    OriginalPathGenerations[key] = unchecked(originalGeneration + 1);
                }
            }
        }
    }

    /// <summary>
    ///     Marks every distinct gate key of <paramref name="rootSet" /> as having advanced its
    ///     <c>OriginalPathGenerations</c> only. Used when a batch that already published
    ///     <see cref="LibraryMutationScope.NonOriginalOnly" /> subsequently escalates to
    ///     <see cref="LibraryMutationScope.OriginalArchivePaths" /> so <c>Generations</c> is not
    ///     double-incremented.
    /// </summary>
    internal static void PublishOriginalPathsOnly(LibraryRootSet rootSet)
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
                OriginalPathGenerations.TryGetValue(key, out long originalGeneration);
                OriginalPathGenerations[key] = unchecked(originalGeneration + 1);
            }
        }
    }

    /// <summary>
    ///     Waits for exclusive use of every gate key in <paramref name="rootSet" />, releasing every
    ///     already-acquired key in reverse on cancellation or failure.
    /// </summary>
    internal static Task<LibraryArchiveMutationLease> AcquireAsync(
        LibraryRootSet rootSet,
        CancellationToken cancellationToken = default
    ) => AcquireManyAsync(rootSet, isReader: false, cancellationToken);

    /// <summary>
    ///     Waits for shared read use of every gate key in <paramref name="rootSet" />, releasing every
    ///     already-acquired key in reverse on cancellation or failure. Concurrent readers may hold the
    ///     same gate key together; writers wait for every reader and readers queue behind a waiting
    ///     writer so a queued writer cannot be starved by later readers.
    /// </summary>
    internal static Task<LibraryArchiveMutationLease> AcquireReadAsync(
        LibraryRootSet rootSet,
        CancellationToken cancellationToken = default
    ) => AcquireManyAsync(rootSet, isReader: true, cancellationToken);

    private static async Task<LibraryArchiveMutationLease> AcquireManyAsync(
        LibraryRootSet rootSet,
        bool isReader,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(rootSet);

        IReadOnlyList<string> keys = rootSet.GateKeys;
        if (keys.Count == 0)
        {
            return new LibraryArchiveMutationLease(NoOpScope.Instance);
        }

        var acquired = new List<HeldKey>(keys.Count);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string key in keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Entry entry = await AcquireKeyAsync(key, isReader, cancellationToken)
                    .ConfigureAwait(false);
                acquired.Add(new HeldKey(key, entry, isReader));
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
    ///     wait is bounded by other in-process mutations/readers holding the same gate keys.
    /// </summary>
    internal static LibraryArchiveMutationLease Acquire(LibraryRootSet rootSet)
    {
        ArgumentNullException.ThrowIfNull(rootSet);

        IReadOnlyList<string> keys = rootSet.GateKeys;
        if (keys.Count == 0)
        {
            return new LibraryArchiveMutationLease(NoOpScope.Instance);
        }

        var acquired = new List<HeldKey>(keys.Count);
        try
        {
            foreach (string key in keys)
            {
                Entry entry = AcquireKey(key, isReader: false);
                acquired.Add(new HeldKey(key, entry, false));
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
    ///     immediately. Returns null when any key is busy (including one with queued waiters), after
    ///     releasing every partially acquired key in reverse. An empty root set yields an empty lease.
    /// </summary>
    internal static LibraryArchiveMutationLease? TryAcquire(LibraryRootSet rootSet)
    {
        ArgumentNullException.ThrowIfNull(rootSet);

        IReadOnlyList<string> keys = rootSet.GateKeys;
        if (keys.Count == 0)
        {
            return new LibraryArchiveMutationLease(NoOpScope.Instance);
        }

        var acquired = new List<HeldKey>(keys.Count);
        foreach (string key in keys)
        {
            Entry entry = Rent(key);
            bool taken;
            lock (Sync)
            {
                taken = CanGrantDirectLocked(entry, isReader: false);
                if (taken)
                {
                    entry.WriterActive = true;
                }
                else
                {
                    ReturnLocked(key, entry);
                }
            }

            if (!taken)
            {
                ReleaseAcquired(acquired);
                return null;
            }

            acquired.Add(new HeldKey(key, entry, false));
        }

        return new LibraryArchiveMutationLease(new Scope(acquired.ToArray()));
    }

    private static async Task<Entry> AcquireKeyAsync(
        string key,
        bool isReader,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Entry entry = Rent(key);
        Waiter? waiter = null;
        bool granted = false;
        lock (Sync)
        {
            if (CanGrantDirectLocked(entry, isReader))
            {
                GrantLocked(entry, isReader);
                granted = true;
            }
            else
            {
                waiter = new Waiter(
                    key,
                    entry,
                    isReader ? WaiterKind.Reader : WaiterKind.Writer,
                    cancellationToken
                )
                {
                    State = WaiterState.Waiting,
                };
                waiter.Node = entry.Waiters.AddLast(waiter);
            }
        }

        if (granted)
        {
            return entry;
        }

        // Cancellation removes the queued waiter under Sync and returns its reference; a grant
        // that wins the race with cancellation is detected after awaiting and released below.
        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state => CancelWaiter((Waiter)state!),
            waiter,
            useSynchronizationContext: false
        );
        await waiter!.Completion.Task.ConfigureAwait(false);
        WaiterGrantedResumedForTests?.Invoke(key);

        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseKey(key, entry, isReader);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return entry;
    }

    private static Entry AcquireKey(string key, bool isReader)
    {
        Entry entry = Rent(key);
        Waiter waiter;
        lock (Sync)
        {
            if (CanGrantDirectLocked(entry, isReader))
            {
                GrantLocked(entry, isReader);
                return entry;
            }

            waiter = new Waiter(
                key,
                entry,
                isReader ? WaiterKind.Reader : WaiterKind.Writer,
                CancellationToken.None
            )
            {
                State = WaiterState.Waiting,
            };
            waiter.Node = entry.Waiters.AddLast(waiter);
        }

        // Completion is completed synchronously by the releasing holder under Sync, so blocking
        // here is context-free (matching the previous SemaphoreSlim.Wait behavior).
        waiter.Completion.Task.GetAwaiter().GetResult();
        return entry;
    }

    private static bool CanGrantDirectLocked(Entry entry, bool isReader) =>
        !entry.WriterActive && entry.Waiters.Count == 0 && (isReader || entry.ActiveReaders == 0);

    private static void GrantLocked(Entry entry, bool isReader)
    {
        if (isReader)
        {
            entry.ActiveReaders++;
        }
        else
        {
            entry.WriterActive = true;
        }
    }

    private static void CancelWaiter(Waiter waiter)
    {
        bool removed = false;
        lock (Sync)
        {
            if (waiter.State != WaiterState.Waiting)
            {
                return;
            }

            waiter.State = WaiterState.Cancelled;
            if (waiter.Node is not null)
            {
                waiter.Entry.Waiters.Remove(waiter.Node);
                waiter.Node = null;
            }

            removed = true;
            PumpWaitersLocked(waiter.Entry);
            ReturnLocked(waiter.Key, waiter.Entry);
        }

        if (removed)
        {
            waiter.Completion.TrySetCanceled(waiter.CancellationToken);
        }
    }

    private static void ReleaseKey(string key, Entry entry, bool isReader)
    {
        lock (Sync)
        {
            if (isReader)
            {
                entry.ActiveReaders--;
            }
            else
            {
                entry.WriterActive = false;
            }

            PumpWaitersLocked(entry);
            ReturnLocked(key, entry);
        }
    }

    private static void PumpWaitersLocked(Entry entry)
    {
        while (entry.Waiters.First is not null)
        {
            Waiter next = entry.Waiters.First.Value;
            if (next.Kind == WaiterKind.Writer)
            {
                if (entry.WriterActive || entry.ActiveReaders > 0)
                {
                    return;
                }

                entry.Waiters.RemoveFirst();
                next.Node = null;
                next.State = WaiterState.Granted;
                entry.WriterActive = true;
                next.Completion.TrySetResult(true);
                return;
            }

            if (entry.WriterActive)
            {
                return;
            }

            // Readers ahead of a queued writer are granted as one batch; readers queued behind that
            // writer stay queued until it is granted and released, so a queued writer is never
            // overtaken by later readers.
            entry.Waiters.RemoveFirst();
            next.Node = null;
            next.State = WaiterState.Granted;
            entry.ActiveReaders++;
            next.Completion.TrySetResult(true);
        }
    }

    private static void ReleaseAcquired(List<HeldKey> acquired)
    {
        for (int i = acquired.Count - 1; i >= 0; i--)
        {
            ReleaseKey(acquired[i].Key, acquired[i].Entry, acquired[i].IsReader);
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

    private static void ReturnLocked(string key, Entry entry)
    {
        if (--entry.References == 0)
        {
            Gates.Remove(key);
        }

        SignalReferencesChangedLocked();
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
    ) => AreGenerationMapCurrent(Generations, generations, out versionChanged);

    /// <summary>
    ///     Whether every pair in <paramref name="originalPathGenerations" /> matches the
    ///     coordinator's current <c>OriginalPathGenerations</c> (a missing key counts as 0).
    /// </summary>
    internal static bool AreOriginalPathGenerationsCurrent(
        IReadOnlyDictionary<string, long> originalPathGenerations,
        out bool versionChanged
    ) =>
        AreGenerationMapCurrent(
            OriginalPathGenerations,
            originalPathGenerations,
            out versionChanged
        );

    private static bool AreGenerationMapCurrent(
        Dictionary<string, long> currentMap,
        IReadOnlyDictionary<string, long> captured,
        out bool versionChanged
    )
    {
        ArgumentNullException.ThrowIfNull(captured);

        versionChanged = false;
        lock (Sync)
        {
            foreach (KeyValuePair<string, long> pair in captured)
            {
                currentMap.TryGetValue(pair.Key, out long current);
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
