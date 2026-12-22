using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Cached complete original archive index for one library. A concurrent invalidation discards an
/// in-flight reload and retries; after bounded attempts it fails closed with a stale-marked index
/// so callers never treat stale ownership data as fresh.
/// </summary>
internal sealed class CachedOriginalArchiveIndex
{
    private const int MaxReloadAttempts = 3;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private OriginalArchiveIndex? _index;
    private long _generation;

    private static bool IsFreshCachedIndex(
        OriginalArchiveIndex? index,
        out bool mutationVersionChanged
    )
    {
        mutationVersionChanged = false;
        if (index is null)
        {
            return false;
        }

        bool stampVersionChanged = false;
        if (index.MutationStamp.IsVersioned)
        {
            index.MutationStamp.GetCurrentRefusal(out stampVersionChanged);
        }

        string? reason = index.GetMutationStaleReason(out bool staleVersionChanged);
        mutationVersionChanged = stampVersionChanged || staleVersionChanged;
        return reason is null;
    }

    public Task<OriginalArchiveIndex> GetAsync(
        Func<CancellationToken, Task<OriginalArchiveIndex>> load,
        CancellationToken cancellationToken
    ) => GetAsync((token, _) => load(token), cancellationToken);

    internal async Task<OriginalArchiveIndex> GetAsync(
        Func<CancellationToken, bool, Task<OriginalArchiveIndex>> load,
        CancellationToken cancellationToken
    )
    {
        bool forceSourceRefresh = false;
        for (int attempt = 0; ; attempt++)
        {
            long observedGeneration;
            OriginalArchiveIndex? current;
            lock (_sync)
            {
                current = _index;
                if (IsFreshCachedIndex(current, out _))
                {
                    return current!;
                }

                observedGeneration = _generation;
            }

            await _reloadGate.WaitAsync(cancellationToken);
            try
            {
                bool refreshMutationChangedSources;
                lock (_sync)
                {
                    current = _index;
                    if (IsFreshCachedIndex(current, out bool mutationVersionChanged))
                    {
                        return current!;
                    }

                    // A stale baseline rejected because the mutation version moved predates the
                    // change: its cached library graph and title/ownership snapshots may be from
                    // before the mutation, so the reload must refresh them instead of deriving
                    // the new-version index from them.
                    refreshMutationChangedSources =
                        forceSourceRefresh || (current is not null && mutationVersionChanged);
                    observedGeneration = _generation;
                }

                OriginalArchiveIndex loaded;
                try
                {
                    loaded = await load(cancellationToken, refreshMutationChangedSources);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    loaded = OriginalArchiveIndex.FromEntries(
                        [],
                        isComplete: false,
                        failureReason: $"could not reload the original archive index: {ex.Message}"
                    );
                }

                // A load whose paired mutation stamp advanced while it ran was derived from a
                // graph/title view that predates the publication: it must never be published as
                // fresh. Retry with a source refresh (bounded), and on the final attempt return
                // the invalidated index so callers fail closed instead of trusting old titles.
                bool loadedMutationAdvanced = false;
                if (loaded.MutationStamp.IsVersioned)
                {
                    loaded.MutationStamp.GetCurrentRefusal(out loadedMutationAdvanced);
                }

                loaded.GetMutationStaleReason(out bool loadedIndexVersionAdvanced);
                loadedMutationAdvanced |= loadedIndexVersionAdvanced;

                lock (_sync)
                {
                    if (_generation == observedGeneration && !loadedMutationAdvanced)
                    {
                        _index = loaded;
                        return loaded;
                    }
                }

                // An invalidation happened while this load was in flight, or its mutation
                // stamp advanced: never publish or return it fresh without a retry.
                loaded.Invalidate();
                if (loadedMutationAdvanced)
                {
                    forceSourceRefresh = true;
                }

                if (attempt + 1 >= MaxReloadAttempts)
                {
                    // Constant invalidation/mutation change: return a stale-marked index so every
                    // evaluation fails closed instead of publishing a stale index as fresh.
                    return loaded;
                }
            }
            finally
            {
                _reloadGate.Release();
            }
        }
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            _generation++;
            _index?.Invalidate();
        }
    }

    /// <summary>
    /// Re-captures the current mutation version baseline on a still-current complete cached
    /// index after the checker's own successful held-gate batch published its version bump.
    /// Stale/incomplete snapshots are left untouched so the next load reloads fresh. The
    /// refreshed index shares entry storage with the old one; the old instance is never
    /// invalidated or mutated, and its readers fail closed through the generation mismatch.
    /// </summary>
    internal void RefreshBaselineIfCurrent(LibraryRootSet libraryRoots)
    {
        lock (_sync)
        {
            OriginalArchiveIndex? current = _index;
            if (current is null || current.IsStale || !current.IsComplete)
            {
                return;
            }

            OriginalArchiveIndex? refreshed = current.RefreshMutationVersionBaseline(libraryRoots);
            if (refreshed is null)
            {
                return;
            }

            _index = refreshed;
        }
    }

    /// <summary>
    /// Compatibility overload resolving <paramref name="libraryRoots" /> once through
    /// <see cref="LibraryRootSet.Create" />; see
    /// <see cref="RefreshBaselineIfCurrent(LibraryRootSet)" />.
    /// </summary>
    internal void RefreshBaselineIfCurrent(IEnumerable<string?> libraryRoots) =>
        RefreshBaselineIfCurrent(LibraryRootSet.Create(libraryRoots));

    internal bool TryPublishDelta(
        OriginalArchiveIndex expectedBase,
        int chapterId,
        IReadOnlyList<string> newPaths
    )
    {
        lock (_sync)
        {
            if (
                !ReferenceEquals(_index, expectedBase)
                || !expectedBase.IsComplete
                || expectedBase.IsStale
            )
            {
                return false;
            }

            OriginalArchiveIndex? newIndex = expectedBase.TryReplaceChapterEntries(
                chapterId,
                newPaths
            );
            if (newIndex is null)
            {
                _generation++;
                _index?.Invalidate();
                return false;
            }

            _generation++;
            expectedBase.Invalidate();
            _index = newIndex;
            return true;
        }
    }
}
