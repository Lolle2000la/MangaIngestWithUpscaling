using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
///     Process-scoped singleton cache holding at most one immutable <see cref="OriginalArchiveIndex" />
///     snapshot per library, validated against the library's exact <see cref="LibraryRootSet" /> and
///     the coordinator's <see cref="LibraryMutationScope.OriginalArchivePaths" /> generations.
///     Non-original writes (for example upscaled-only output or <c>IsUpscaled</c> updates) leave
///     cached snapshots valid, while any original-path mutation or root-set change immediately misses
///     and reloads fail-closed.
/// </summary>
public interface IOriginalArchiveIndexCache
{
    /// <summary>
    ///     Returns an isolated O(1) <see cref="OriginalArchiveIndex.Clone" /> when a complete,
    ///     non-stale snapshot for <paramref name="library" />'s exact root set and current
    ///     original-path generations is already cached; otherwise returns null.
    /// </summary>
    OriginalArchiveIndex? TryGetCurrent(Library library);

    /// <summary>
    ///     Returns an isolated O(1) <see cref="OriginalArchiveIndex.Clone" /> from the cache on a
    ///     valid hit, or loads and validates a fresh snapshot via
    ///     <see cref="OriginalArchiveIndex.LoadForLibraryAsync(ApplicationDbContext, Library, CancellationToken)" />
    ///     on a miss/stale entry. Concurrent misses for the same library share one in-flight load.
    ///     Incomplete, stale, root-mismatched or concurrently invalidated loads are never cached.
    /// </summary>
    Task<OriginalArchiveIndex> GetOrLoadAsync(
        ApplicationDbContext dbContext,
        Library library,
        CancellationToken cancellationToken = default
    );

    /// <summary>Drops any cached snapshot for <paramref name="libraryId" />.</summary>
    void Invalidate(int libraryId);

    /// <summary>Drops every cached library snapshot.</summary>
    void Clear();
}

/// <summary>
///     Default singleton implementation of <see cref="IOriginalArchiveIndexCache" />. Stores only
///     immutable <see cref="OriginalArchiveIndex" /> snapshots — never <see cref="PathResolutionContext" />
///     or database contexts — and always hands out O(1) clones so caller-side invalidation cannot
///     poison the shared cached instance.
/// </summary>
public sealed class OriginalArchiveIndexCache : IOriginalArchiveIndexCache
{
    private sealed class Slot
    {
        public object Sync { get; } = new();
        public SemaphoreSlim ReloadGate { get; } = new(1, 1);
        public OriginalArchiveIndex? Snapshot { get; set; }
        public long Generation { get; set; }
    }

    private readonly ConcurrentDictionary<int, Slot> _slots = new();

    /// <inheritdoc />
    public OriginalArchiveIndex? TryGetCurrent(Library library)
    {
        if (library is null || library.Id == 0)
        {
            return null;
        }

        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        LibraryRootSet requiredRoots = LibraryRootSet.Create(roots);
        if (requiredRoots.IsEmpty || !_slots.TryGetValue(library.Id, out Slot? slot))
        {
            return null;
        }

        lock (slot.Sync)
        {
            OriginalArchiveIndex? current = slot.Snapshot;
            return IsUsable(current, requiredRoots) ? current!.Clone() : null;
        }
    }

    /// <inheritdoc />
    public async Task<OriginalArchiveIndex> GetOrLoadAsync(
        ApplicationDbContext dbContext,
        Library library,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        if (library is null || library.Id == 0)
        {
            return await OriginalArchiveIndex
                .LoadForLibraryAsync(dbContext, library!, cancellationToken)
                .ConfigureAwait(false);
        }

        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        LibraryRootSet requiredRoots = LibraryRootSet.Create(roots);
        if (requiredRoots.IsEmpty)
        {
            return await OriginalArchiveIndex
                .LoadForLibraryAsync(dbContext, library, cancellationToken)
                .ConfigureAwait(false);
        }

        Slot slot = _slots.GetOrAdd(library.Id, static _ => new Slot());

        lock (slot.Sync)
        {
            OriginalArchiveIndex? current = slot.Snapshot;
            if (IsUsable(current, requiredRoots))
            {
                return current!.Clone();
            }
        }

        await slot.ReloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long observedGeneration;
            lock (slot.Sync)
            {
                OriginalArchiveIndex? current = slot.Snapshot;
                if (IsUsable(current, requiredRoots))
                {
                    return current!.Clone();
                }

                observedGeneration = slot.Generation;
            }

            OriginalArchiveIndex loaded = await OriginalArchiveIndex
                .LoadForLibraryAsync(dbContext, library, cancellationToken)
                .ConfigureAwait(false);

            if (IsUsable(loaded, requiredRoots))
            {
                lock (slot.Sync)
                {
                    if (slot.Generation == observedGeneration)
                    {
                        slot.Snapshot = loaded;
                        return loaded.Clone();
                    }
                }

                // Invalidated while loading: return an uncached stale snapshot so callers retry or
                // fail closed instead of trusting a pre-invalidation view.
                loaded.Invalidate();
            }

            return loaded;
        }
        finally
        {
            slot.ReloadGate.Release();
        }
    }

    /// <inheritdoc />
    public void Invalidate(int libraryId)
    {
        if (!_slots.TryGetValue(libraryId, out Slot? slot))
        {
            return;
        }

        OriginalArchiveIndex? previous;
        lock (slot.Sync)
        {
            slot.Generation++;
            previous = slot.Snapshot;
            slot.Snapshot = null;
        }

        previous?.Invalidate();
    }

    /// <inheritdoc />
    public void Clear()
    {
        foreach (int libraryId in _slots.Keys.ToArray())
        {
            Invalidate(libraryId);
        }
    }

    private static bool IsUsable(OriginalArchiveIndex? snapshot, LibraryRootSet requiredRoots)
    {
        if (snapshot is null || snapshot.IsStale || !snapshot.IsComplete)
        {
            return false;
        }

        if (!snapshot.MutationStamp.IsVersioned)
        {
            return false;
        }

        if (!snapshot.MutationStamp.RootSet.Equals(requiredRoots))
        {
            return false;
        }

        if (!snapshot.MutationStamp.Covers(requiredRoots))
        {
            return false;
        }

        return snapshot.MutationStamp.GetOriginalPathsCurrentRefusal(out _) is null;
    }
}
