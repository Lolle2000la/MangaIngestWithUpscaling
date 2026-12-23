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
///     sweep reloading an epoch index. Exclusive <see cref="AcquireAsync" /> / <see cref="Acquire" />
///     / <see cref="TryAcquire" /> acquisitions are writers; <see cref="AcquireReadAsync" /> holds a
///     shared read lease that multiple readers may hold concurrently while blocking writers. A
///     writer queued behind active readers is not starved: readers that arrive after it wait behind
///     it, and readers already queued ahead of a writer are granted as a batch.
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
///     <para>
///         This type is a thin facade: gate state lives in <see cref="LibraryMutationCoordinator" />,
///         resolved roots in <see cref="LibraryRootSet" /> and captured versions in
///         <see cref="LibraryMutationStamp" />. Each entry point resolves its roots exactly once.
///     </para>
/// </remarks>
public static class LibraryArchiveMutationGate
{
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
        LibraryRootSet rootSet = LibraryRootSet.Create(libraryRoots);
        return await LibraryMutationCoordinator
            .AcquireAsync(rootSet, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Waits for shared read use of every valid library root in <paramref name="libraryRoots" />.
    ///     Multiple read leases may hold the same root concurrently; an exclusive writer waits for
    ///     every reader and a reader that arrives after a writer has queued waits behind that writer.
    ///     Gate keys are deduplicated and acquired in case-insensitive sorted order; on cancellation
    ///     or failure every already-acquired key is released in reverse before the exception
    ///     propagates.
    /// </summary>
    public static async Task<LibraryArchiveMutationLease> AcquireReadAsync(
        IEnumerable<string?> libraryRoots,
        CancellationToken cancellationToken = default
    )
    {
        LibraryRootSet rootSet = LibraryRootSet.Create(libraryRoots);
        return await LibraryMutationCoordinator
            .AcquireReadAsync(rootSet, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Blocking variant of <see cref="AcquireAsync" />. Its wait is bounded by other in-process
    ///     mutations holding the same library roots.
    /// </summary>
    public static LibraryArchiveMutationLease Acquire(IEnumerable<string?> libraryRoots)
    {
        LibraryRootSet rootSet = LibraryRootSet.Create(libraryRoots);
        return LibraryMutationCoordinator.Acquire(rootSet);
    }

    /// <summary>
    ///     Non-blocking variant of <see cref="Acquire" />: attempts to acquire every valid library
    ///     root immediately with <c>Wait(0)</c>. If any key is busy (or acquisition fails), every
    ///     already-acquired key is released in reverse and null is returned. Returns an empty lease
    ///     when there are no valid roots.
    /// </summary>
    public static LibraryArchiveMutationLease? TryAcquire(IEnumerable<string?> libraryRoots)
    {
        LibraryRootSet rootSet = LibraryRootSet.Create(libraryRoots);
        return LibraryMutationCoordinator.TryAcquire(rootSet);
    }

    /// <summary>
    ///     Acquires a <see cref="LibraryMutationBatch" /> for every valid library root in
    ///     <paramref name="libraryRoots" />, waiting when another mutation holds a root. The root
    ///     set is resolved once and shared with the batch.
    /// </summary>
    public static async Task<LibraryMutationBatch> AcquireBatchAsync(
        IEnumerable<string?> libraryRoots,
        CancellationToken cancellationToken = default
    )
    {
        string?[] roots = libraryRoots.ToArray();
        LibraryRootSet rootSet = LibraryRootSet.Create(roots);
        LibraryArchiveMutationLease lease = await LibraryMutationCoordinator
            .AcquireAsync(rootSet, cancellationToken)
            .ConfigureAwait(false);
        return new LibraryMutationBatch(roots, rootSet, lease);
    }

    /// <summary>
    ///     Blocking batch acquisition, symmetrical with <see cref="AcquireBatchAsync" />. The root
    ///     set is resolved once and shared with the batch.
    /// </summary>
    public static LibraryMutationBatch AcquireBatch(IEnumerable<string?> libraryRoots)
    {
        string?[] roots = libraryRoots.ToArray();
        LibraryRootSet rootSet = LibraryRootSet.Create(roots);
        LibraryArchiveMutationLease lease = LibraryMutationCoordinator.Acquire(rootSet);
        return new LibraryMutationBatch(roots, rootSet, lease);
    }

    /// <summary>
    ///     Non-blocking batch acquisition. Returns null when any required library root is busy,
    ///     releasing every partially acquired key first.
    /// </summary>
    public static LibraryMutationBatch? TryAcquireBatch(IEnumerable<string?> libraryRoots)
    {
        string?[] roots = libraryRoots.ToArray();
        LibraryRootSet rootSet = LibraryRootSet.Create(roots);
        LibraryArchiveMutationLease? lease = LibraryMutationCoordinator.TryAcquire(rootSet);
        return lease is null ? null : new LibraryMutationBatch(roots, rootSet, lease);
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

        LibraryMutationCoordinator.Publish(LibraryRootSet.Create(libraryRoots));
    }

    /// <summary>
    ///     Returns an immutable snapshot of the current per-key versions for every valid gate key
    ///     derived from <paramref name="libraryRoots" /> (including lexical and resolved keys from
    ///     <see cref="PhysicalPathResolver.GetGateKeys" />); invalid roots are omitted.
    /// </summary>
    public static IReadOnlyDictionary<string, long> GetMutationVersions(
        IEnumerable<string?> libraryRoots
    ) => LibraryMutationCoordinator.CaptureStamp(libraryRoots).Generations;

    /// <summary>
    ///     Whether any key in a captured version map has a different current version. An empty map
    ///     (unversioned snapshot) never reflects a tracked version and is treated as changed, so
    ///     callers fail closed instead of accepting it as current.
    /// </summary>
    public static bool HasMutationVersionChanged(IReadOnlyDictionary<string, long> capturedVersions)
    {
        ArgumentNullException.ThrowIfNull(capturedVersions);
        if (capturedVersions.Count == 0)
        {
            return true;
        }

        return !LibraryMutationCoordinator.AreGenerationsCurrent(capturedVersions, out _);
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

        LibraryRootSet rootSet = LibraryRootSet.Create(libraryRoots);
        if (rootSet.GateKeys.Count == 0)
        {
            return true;
        }

        if (capturedVersions.Count == 0)
        {
            return false;
        }

        return LibraryMutationCoordinator.CoversGenerations(capturedVersions, rootSet);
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
        LibraryRootSet rootSet = LibraryRootSet.Create([libraryRoot]);
        await LibraryMutationCoordinator
            .WaitForKeysReferencesAtLeastAsync(rootSet.GateKeys, expected, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Whether any gate key derived from <paramref name="libraryRoot" /> currently has a tracked
    ///     entry. Tests use it to prove the entry is dropped once its last holder releases it.
    /// </summary>
    internal static bool IsTracked(string? libraryRoot)
    {
        LibraryRootSet rootSet = LibraryRootSet.Create([libraryRoot]);
        return LibraryMutationCoordinator.AnyTracked(rootSet.GateKeys);
    }

    /// <summary>
    ///     The highest reference count among the gate keys of <paramref name="libraryRoot" />, zero
    ///     when untracked. Tests use it to observe queued waiters.
    /// </summary>
    internal static int ReferencesFor(string? libraryRoot)
    {
        LibraryRootSet rootSet = LibraryRootSet.Create([libraryRoot]);
        return LibraryMutationCoordinator.ReferencesForKeys(rootSet.GateKeys);
    }

    internal static IReadOnlyCollection<string> GetGateKeysForRoots(
        IEnumerable<string?> libraryRoots
    ) => LibraryRootSet.Create(libraryRoots).GateKeys;
}
