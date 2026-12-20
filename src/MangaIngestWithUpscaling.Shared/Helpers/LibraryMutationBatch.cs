namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Exclusive library-root gate ownership for one mutation batch. The batch owns the gate lease
///     for every supplied library root and records whether a destructive mutation may have started.
///     Calling <see cref="MarkMutationStarting" /> immediately before the first destructive write
///     keeps a nested evaluation inside the same held-gate batch watching the same (not yet
///     advanced) mutation versions; disposing the batch then publishes one atomic mutation version
///     bump for every covered root while the gate is still held, and only afterwards releases it.
/// </summary>
public sealed class LibraryMutationBatch : IDisposable, IAsyncDisposable
{
    private readonly string?[] _roots;
    private readonly HashSet<string> _coveredGateKeys;
    private readonly LibraryArchiveMutationLease _lease;
    private int _mutationStarted;
    private int _versionPublished;
    private int _disposed;

    /// <summary>
    ///     The library roots this batch acquired and covers. Used by callers that only hold the
    ///     batch to recover the required root coverage context for snapshot validation.
    /// </summary>
    public IReadOnlyCollection<string?> LibraryRoots => _roots;

    internal LibraryMutationBatch(
        IEnumerable<string?> libraryRoots,
        LibraryArchiveMutationLease lease
    )
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        _lease = lease ?? throw new ArgumentNullException(nameof(lease));
        _roots = libraryRoots.ToArray();
        _coveredGateKeys = new HashSet<string>(
            LibraryArchiveMutationGate.GetGateKeysForRoots(_roots),
            StringComparer.OrdinalIgnoreCase
        );
    }

    /// <summary>True once <see cref="MarkMutationStarting" /> has been called.</summary>
    public bool MutationStarted => Volatile.Read(ref _mutationStarted) != 0;

    /// <summary>True once the batch has published its mutation version bump.</summary>
    public bool MutationVersionPublished => Volatile.Read(ref _versionPublished) != 0;

    /// <summary>True after the batch has been disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    ///     Records that this batch may mutate the library. Idempotent, and does not advance the
    ///     mutation version yet so nested evaluations under the same held-gate batch still see the
    ///     versions the batch's index was loaded with. Call immediately before the first destructive
    ///     filesystem or database write.
    /// </summary>
    public void MarkMutationStarting()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        Interlocked.Exchange(ref _mutationStarted, 1);
    }

    /// <summary>
    ///     Publishes this batch's mutation version bump for every covered library root while the
    ///     batch still holds the library gate. Idempotent. Does nothing when the batch never marked
    ///     a mutation as starting unless the caller explicitly asks for publication.
    /// </summary>
    public void PublishMutationVersion()
    {
        if (MutationVersionPublished)
        {
            return;
        }

        ObjectDisposedException.ThrowIf(IsDisposed, this);
        PublishVersionCore();
    }

    /// <summary>True when <paramref name="libraryRoot" />'s gate keys are all covered by this batch.</summary>
    public bool Covers(string? libraryRoot)
    {
        IReadOnlyList<string> keys = PhysicalPathResolverKeys(libraryRoot);
        if (keys.Count == 0)
        {
            return false;
        }

        foreach (string key in keys)
        {
            if (!_coveredGateKeys.Contains(key))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     True when every valid root in <paramref name="libraryRoots" /> has all of its gate keys
    ///     covered by this batch. An empty root set is trivially covered.
    /// </summary>
    public bool CoversAll(IEnumerable<string?> libraryRoots)
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        foreach (string? root in libraryRoots)
        {
            IReadOnlyList<string> keys = PhysicalPathResolverKeys(root);
            if (keys.Count == 0)
            {
                continue;
            }

            foreach (string key in keys)
            {
                if (!_coveredGateKeys.Contains(key))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    ///     Publishes an unpublished mutation version while still holding the library gate, then
    ///     releases the gate even when publication throws.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (MutationStarted)
            {
                PublishVersionCore();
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

    private void PublishVersionCore()
    {
        if (Interlocked.Exchange(ref _versionPublished, 1) != 0)
        {
            return;
        }

        // MarkLibraryMutated updates every derived gate key under one lock, so readers observe the
        // whole root set advancing together while the held gate blocks competing writers.
        LibraryArchiveMutationGate.MarkLibraryMutated(_roots);
    }

    private static IReadOnlyList<string> PhysicalPathResolverKeys(string? libraryRoot)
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
            return [];
        }
    }
}
