namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Exclusive library-root gate ownership for one mutation batch. The batch owns the gate lease
///     for every supplied library root and records whether a destructive mutation may have started.
///     Calling <see cref="MarkMutationStarting" /> immediately before the first destructive write
///     keeps a nested evaluation inside the same held-gate batch watching the same (not yet
///     advanced) mutation versions; disposing the batch then publishes one atomic mutation version
///     bump for every covered root while the gate is still held, and only afterwards releases it.
/// </summary>
/// <remarks>
///     The mark/publish/dispose transitions are serialised under a state lock so concurrent explicit
///     <see cref="PublishMutationVersion" /> and <see cref="Dispose" /> publish at most once, and a
///     <see cref="MarkMutationStarting" /> racing <see cref="Dispose" /> either publishes through
///     the disposal or throws instead of silently dropping the publication.
/// </remarks>
public sealed class LibraryMutationBatch : IDisposable, IAsyncDisposable
{
    private readonly string?[] _roots;
    private readonly LibraryRootSet _rootSet;
    private readonly HashSet<string> _coveredGateKeys;
    private readonly LibraryArchiveMutationLease _lease;

    // Guards the three state flags below; public properties read them with volatile semantics.
    private readonly object _stateSync = new();

    private int _mutationStarted;
    private int _originalMutationStarted;
    private int _versionPublished;
    private int _originalVersionPublished;
    private int _disposed;

    /// <summary>
    ///     The library roots this batch acquired and covers. Used by callers that only hold the
    ///     batch to recover the required root coverage context for snapshot validation.
    /// </summary>
    public IReadOnlyCollection<string?> LibraryRoots => _roots;

    /// <summary>
    ///     The root set this batch resolved once at acquisition; gate coverage checks and mutation
    ///     publication reuse it without re-resolving.
    /// </summary>
    public LibraryRootSet RootSet => _rootSet;

    internal LibraryMutationBatch(
        IEnumerable<string?> libraryRoots,
        LibraryRootSet rootSet,
        LibraryArchiveMutationLease lease
    )
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        ArgumentNullException.ThrowIfNull(rootSet);
        _lease = lease ?? throw new ArgumentNullException(nameof(lease));
        _rootSet = rootSet;
        _roots = libraryRoots.ToArray();
        _coveredGateKeys = new HashSet<string>(rootSet.GateKeys, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True once <see cref="MarkMutationStarting" /> has been called.</summary>
    public bool MutationStarted => Volatile.Read(ref _mutationStarted) != 0;

    /// <summary>True once the batch has published its mutation version bump.</summary>
    public bool MutationVersionPublished => Volatile.Read(ref _versionPublished) != 0;

    /// <summary>True after the batch has been disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    ///     Records that this batch may mutate the library with default
    ///     <see cref="LibraryMutationScope.OriginalArchivePaths" /> scope. Idempotent, and does not
    ///     advance the mutation version yet so nested evaluations under the same held-gate batch
    ///     still see the versions the batch's index was loaded with. Call immediately before the
    ///     first destructive filesystem or database write.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    public void MarkMutationStarting() =>
        MarkMutationStarting(LibraryMutationScope.OriginalArchivePaths);

    /// <summary>
    ///     Records that this batch may mutate the library, but strictly outside any original
    ///     archive path, series title, chapter row path or library root mapping. Disposal advances
    ///     <c>Generations</c> while leaving <c>OriginalPathGenerations</c> untouched unless another
    ///     call in this batch marks <see cref="LibraryMutationScope.OriginalArchivePaths" />.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    public void MarkNonOriginalMutationStarting() =>
        MarkMutationStarting(LibraryMutationScope.NonOriginalOnly);

    /// <summary>
    ///     Records that this batch may mutate the library with the specified <paramref name="scope" />.
    ///     If both <see cref="LibraryMutationScope.NonOriginalOnly" /> and
    ///     <see cref="LibraryMutationScope.OriginalArchivePaths" /> are marked on the same batch,
    ///     <see cref="LibraryMutationScope.OriginalArchivePaths" /> wins on publication.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    public void MarkMutationStarting(LibraryMutationScope scope)
    {
        lock (_stateSync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _mutationStarted = 1;
            if (scope == LibraryMutationScope.OriginalArchivePaths)
            {
                _originalMutationStarted = 1;
            }
        }
    }

    /// <summary>
    ///     Publishes this batch's mutation version bump for every covered library root while the
    ///     batch still holds the library gate. Idempotent. Does nothing when the batch never marked
    ///     a mutation as starting unless the caller explicitly asks for publication.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    public void PublishMutationVersion()
    {
        lock (_stateSync)
        {
            if (!NeedsPublishLocked())
            {
                return;
            }

            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            PublishVersionCoreLocked();
        }
    }

    /// <summary>True when <paramref name="libraryRoot" />'s gate keys are all covered by this batch.</summary>
    public bool Covers(string? libraryRoot)
    {
        if (string.IsNullOrWhiteSpace(libraryRoot))
        {
            return false;
        }

        if (_rootSet.TryGetGateKeysForKnownRoot(libraryRoot, out IReadOnlyList<string> knownKeys))
        {
            // Fast path: this root was resolved at acquisition, so its keys are cached.
            return ContainsAll(knownKeys);
        }

        // Fallback preserves symlink-alias coverage: resolve this single root once.
        IReadOnlyList<string> keys = LibraryRootSet.Create([libraryRoot]).GateKeys;
        if (keys.Count == 0)
        {
            return false;
        }

        return ContainsAll(keys);
    }

    /// <summary>
    ///     True when every gate key of <paramref name="requiredRoots" /> is covered by this batch's
    ///     root set.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="requiredRoots" /> is null.
    /// </exception>
    public bool Covers(LibraryRootSet requiredRoots)
    {
        ArgumentNullException.ThrowIfNull(requiredRoots);
        return _rootSet.Covers(requiredRoots);
    }

    /// <summary>
    ///     True when every valid root in <paramref name="libraryRoots" /> has all of its gate keys
    ///     covered by this batch. An empty root set is trivially covered. Roots already known to the
    ///     batch are answered from the cached mapping without resolving again.
    /// </summary>
    public bool CoversAll(IEnumerable<string?> libraryRoots)
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        foreach (string? root in libraryRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            IReadOnlyList<string> keys;
            if (_rootSet.TryGetGateKeysForKnownRoot(root, out IReadOnlyList<string> knownKeys))
            {
                keys = knownKeys;
            }
            else
            {
                keys = LibraryRootSet.Create([root]).GateKeys;
            }

            if (keys.Count == 0)
            {
                continue;
            }

            if (!ContainsAll(keys))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Publishes an unpublished mutation version while still holding the library gate, then
    ///     releases the gate even when publication throws. Idempotent.
    /// </summary>
    public void Dispose()
    {
        bool publishIfStarted;
        lock (_stateSync)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            publishIfStarted = _mutationStarted != 0 && NeedsPublishLocked();
        }

        try
        {
            if (publishIfStarted)
            {
                lock (_stateSync)
                {
                    if (NeedsPublishLocked())
                    {
                        PublishVersionCoreLocked();
                    }
                }
            }
        }
        finally
        {
            _lease.Dispose();
        }
    }

    /// <summary>Disposes synchronously (publication happens before the gate is released).</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private bool ContainsAll(IReadOnlyList<string> keys)
    {
        foreach (string key in keys)
        {
            if (!_coveredGateKeys.Contains(key))
            {
                return false;
            }
        }

        return true;
    }

    private bool NeedsPublishLocked() =>
        _versionPublished == 0 || (_originalMutationStarted != 0 && _originalVersionPublished == 0);

    /// <summary>Publishes this batch's generation bump; the caller must hold <see cref="_stateSync" />.</summary>
    private void PublishVersionCoreLocked()
    {
        // Publish updates every derived gate key under one coordinator lock, so readers observe the
        // whole root set advancing together while the held gate blocks competing writers. The flags
        // are only set after publication succeeds, so a throwing publish stays retryable by an
        // explicit caller (disposal still releases the lease either way).
        // If the batch already published NonOriginalOnly and subsequently escalated to
        // OriginalArchivePaths, advance only OriginalPathGenerations so Generations is not
        // double-incremented.
        if (_versionPublished != 0)
        {
            if (_originalMutationStarted != 0 && _originalVersionPublished == 0)
            {
                LibraryMutationCoordinator.PublishOriginalPathsOnly(_rootSet);
                _originalVersionPublished = 1;
            }

            return;
        }

        // Only publish NonOriginalOnly when the batch explicitly opted into it (and never also
        // marked OriginalArchivePaths). Direct PublishMutationVersion() calls on an unmarked
        // batch must remain fail-closed as OriginalArchivePaths.
        LibraryMutationScope scope =
            _mutationStarted != 0 && _originalMutationStarted == 0
                ? LibraryMutationScope.NonOriginalOnly
                : LibraryMutationScope.OriginalArchivePaths;
        LibraryMutationCoordinator.Publish(_rootSet, scope);
        _versionPublished = 1;
        if (scope == LibraryMutationScope.OriginalArchivePaths)
        {
            _originalVersionPublished = 1;
        }
    }
}
