using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
///     Operation-scoped, explicitly passed holder of validated <see cref="OriginalArchiveIndex" />
///     snapshots — one per slot (library/role key) — so a long flow can reuse a single validated
///     snapshot per library instead of rebuilding a full library index per chapter. There is no
///     ambient or static state: every consumer passes the workspace it owns.
///     <para>
///         Fail-closed contract: a stored snapshot is reused only after it validates as complete,
///         non-stale, version-current and root-covering for the required roots; anything else drops
///         the snapshot and reloads fresh through the supplied loader under the caller's current
///         lease, and a failed or invalid fresh load leaves the slot empty (a null result). Handing
///         a stored snapshot out as a <see cref="OriginalArchiveIndex.Clone" /> keeps boundary
///         invalidation of the returned instance from poisoning the stored one.
///     </para>
///     <para>
///         After a committed boundary mutation the flow settles the affected slots with
///         <see cref="SettleAsync" />, which verifies under a short held validation batch that the
///         only version advance since the stored snapshot was captured is the expected publication
///         (exactly +1 per gate key of the expected published roots, unchanged everywhere else),
///         refreshes the stamp and applies an O(changed chapter) delta. Any deviation drops the
///         snapshot so the next acquisition reloads fresh.
///     </para>
/// </summary>
internal sealed class LibraryIndexWorkspace
{
    private sealed class Slot
    {
        public Slot(LibraryRootSet roots) => Roots = roots;

        /// <summary>The resolved roots this slot's snapshots are validated against.</summary>
        public LibraryRootSet Roots { get; }

        /// <summary>The stored validated snapshot, or null when the slot is empty/poisoned.</summary>
        public OriginalArchiveIndex? Snapshot { get; set; }
    }

    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    /// <summary>
    ///     Stores <paramref name="snapshot" /> in <paramref name="slotKey" /> without validating it;
    ///     the first <see cref="GetOrLoadAsync" /> validates it under its lease and drops it when it
    ///     cannot authorize a mutation. Passing null empties the slot.
    /// </summary>
    public void Seed(string slotKey, LibraryRootSet roots, OriginalArchiveIndex? snapshot)
    {
        ArgumentNullException.ThrowIfNull(slotKey);
        ArgumentNullException.ThrowIfNull(roots);
        _slots[slotKey] = new Slot(roots) { Snapshot = snapshot };
    }

    /// <summary>
    ///     True when <paramref name="slotKey" /> currently holds a snapshot (which may still be
    ///     stale/unvalidated; see <see cref="GetOrLoadAsync" /> for the validated acquisition).
    /// </summary>
    public bool HasSlot(string slotKey) =>
        slotKey is not null
        && _slots.TryGetValue(slotKey, out Slot? slot)
        && slot.Snapshot is not null;

    /// <summary>
    ///     Drops <paramref name="slotKey" />: invalidates the stored snapshot so no later consumer
    ///     can mistake it for current, and removes the slot so the next acquisition reloads fresh.
    /// </summary>
    public void Drop(string slotKey)
    {
        if (slotKey is not null && _slots.Remove(slotKey, out Slot? slot))
        {
            slot.Snapshot?.Invalidate();
        }
    }

    /// <summary>Drops every slot.</summary>
    public void DropAll()
    {
        foreach (string slotKey in _slots.Keys.ToArray())
        {
            Drop(slotKey);
        }
    }

    /// <summary>
    ///     Returns a validated snapshot for <paramref name="slotKey" /> under the caller's current
    ///     lease: the stored snapshot when it is complete, non-stale, version-current and covering
    ///     <paramref name="requiredRoots" /> (returned as a <see cref="OriginalArchiveIndex.Clone" />
    ///     so caller-side invalidation cannot poison the stored instance), otherwise a fresh load
    ///     through <paramref name="loader" /> validated the same way and stored. Returns null and
    ///     leaves the slot empty when no snapshot validates (fail closed).
    /// </summary>
    public async Task<OriginalArchiveIndex?> GetOrLoadAsync(
        string slotKey,
        LibraryRootSet requiredRoots,
        FreshOriginalArchiveIndexLoader loader,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(slotKey);
        ArgumentNullException.ThrowIfNull(requiredRoots);
        ArgumentNullException.ThrowIfNull(loader);

        if (!_slots.TryGetValue(slotKey, out Slot? slot))
        {
            slot = new Slot(requiredRoots);
            _slots[slotKey] = slot;
        }

        OriginalArchiveIndex? stored = slot.Snapshot;
        if (
            stored is not null
            && LibraryMutationValidation.TryValidateVersionedSnapshot(stored, requiredRoots, out _)
        )
        {
            return stored.Clone();
        }

        if (stored is not null)
        {
            // Stale, incomplete, unversioned or uncovered: never reuse, never resurrect.
            stored.Invalidate();
            slot.Snapshot = null;
        }

        OriginalArchiveIndex fresh;
        Task<OriginalArchiveIndex>? loadTask;
        try
        {
            loadTask = loader(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }

        if (loadTask is null)
        {
            return null;
        }

        try
        {
            fresh = await loadTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }

        if (
            fresh is null
            || !LibraryMutationValidation.TryValidateVersionedSnapshot(fresh, requiredRoots, out _)
        )
        {
            fresh?.Invalidate();
            return null;
        }

        slot.Snapshot = fresh;
        return fresh.Clone();
    }

    /// <summary>
    ///     Adapts this workspace to a boundary/session <see cref="FreshOriginalArchiveIndexLoader" />
    ///     parameter. The adapter runs under the caller's held gate: when the stored snapshot is
    ///     current and valid for <paramref name="requiredRoots" /> it returns a
    ///     <see cref="OriginalArchiveIndex.Clone" /> with zero database loads and zero entry rebuilds;
    ///     otherwise it reloads fresh once through <paramref name="loader" /> and returns a clone.
    ///     A null result fails the boundary closed, matching the existing loader contract that the
    ///     returned index is valid for batch validation.
    /// </summary>
    public FreshOriginalArchiveIndexLoader CreateFreshLoaderAdapter(
        string slotKey,
        LibraryRootSet requiredRoots,
        FreshOriginalArchiveIndexLoader loader
    ) =>
        // A null result is the documented fail-closed signal: boundary loaders already treat a
        // null index as a refusal, so the null-forgiving conversion only satisfies the declared
        // non-nullable delegate type.
        async cancellationToken =>
            (
                await GetOrLoadAsync(slotKey, requiredRoots, loader, cancellationToken)
                    .ConfigureAwait(false)
            )!;

    /// <summary>
    ///     Reconciles the stored snapshot of <paramref name="slotKey" /> after a committed boundary
    ///     mutation released its per-step batch. Settlement runs under a short held validation batch
    ///     over the snapshot's full captured roots (never marked, never publishes) — or under
    ///     <paramref name="heldBatch" /> when the caller already holds one that covers the captured
    ///     roots — and verifies that every captured gate key still carries the base version, except
    ///     the gate keys of <paramref name="expectedPublishedRoots" /> which must have advanced by
    ///     exactly one (the expected publication). On success the stamp is refreshed to the current
    ///     generations and <paramref name="applyDelta" /> folds the O(changed chapter) entry delta
    ///     into the refreshed snapshot; the result replaces the stored one. On any verification,
    ///     refresh or delta failure the slot is dropped (snapshot invalidated) so the next
    ///     acquisition reloads fresh; a false return is the fail-closed signal.
    /// </summary>
    /// <param name="slotKey">The slot to settle.</param>
    /// <param name="expectedPublishedRoots">
    ///     The roots whose gate keys the committed mutation published (+1 per key), or null/empty
    ///     when nothing was published and every captured version must be unchanged. Must be
    ///     covered by the stored snapshot's captured roots.
    /// </param>
    /// <param name="applyDelta">
    ///     Applies the entry delta to the stamp-refreshed snapshot and returns the updated index, or
    ///     null when the delta cannot be applied. Null keeps the refreshed snapshot unchanged.
    /// </param>
    /// <param name="heldBatch">
    ///     A batch the caller already holds covering the captured roots; when null a short
    ///     validation batch is acquired and disposed (without publication) here.
    /// </param>
    public async Task<bool> SettleAsync(
        string slotKey,
        LibraryRootSet? expectedPublishedRoots,
        Func<OriginalArchiveIndex, OriginalArchiveIndex?>? applyDelta,
        LibraryMutationBatch? heldBatch = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(slotKey);

        if (
            !_slots.TryGetValue(slotKey, out Slot? slot)
            || slot.Snapshot is not OriginalArchiveIndex stored
        )
        {
            return false;
        }

        LibraryRootSet capturedRoots = stored.MutationStamp.RootSet;
        if (capturedRoots.IsEmpty || !stored.MutationStamp.IsVersioned)
        {
            return FailClosed(slotKey, stored);
        }

        LibraryRootSet publishedRoots = expectedPublishedRoots ?? LibraryRootSet.Empty;
        if (!publishedRoots.IsEmpty && !capturedRoots.Covers(publishedRoots))
        {
            return FailClosed(slotKey, stored);
        }

        LibraryMutationBatch batch;
        LibraryMutationBatch? ownedBatch = null;
        if (heldBatch is not null)
        {
            batch = heldBatch;
        }
        else
        {
            try
            {
                ownedBatch = await LibraryArchiveMutationGate
                    .AcquireBatchAsync(capturedRoots.Roots, cancellationToken)
                    .ConfigureAwait(false);
                batch = ownedBatch;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }

        try
        {
            if (!batch.Covers(capturedRoots))
            {
                return FailClosed(slotKey, stored);
            }

            if (!TryVerifyPublishedGenerations(stored, publishedRoots, out _))
            {
                return FailClosed(slotKey, stored);
            }

            OriginalArchiveIndex? refreshed = stored.RefreshMutationVersionBaseline(capturedRoots);
            if (refreshed is null)
            {
                return FailClosed(slotKey, stored);
            }

            OriginalArchiveIndex result = refreshed;
            if (applyDelta is not null)
            {
                OriginalArchiveIndex? deltaResult;
                try
                {
                    deltaResult = applyDelta(refreshed);
                }
                catch (Exception)
                {
                    return FailClosed(slotKey, stored);
                }

                if (deltaResult is null)
                {
                    return FailClosed(slotKey, stored);
                }

                result = deltaResult;
            }

            slot.Snapshot = result;
            return true;
        }
        finally
        {
            // The validation batch was never marked: disposing publishes nothing.
            ownedBatch?.Dispose();
        }
    }

    /// <summary>
    ///     Verifies under the held validation gate that every gate key captured by
    ///     <paramref name="stored" /> still carries its base generation, except the gate keys of
    ///     <paramref name="publishedRoots" />, which must have advanced by exactly one. Any other
    ///     difference means the expected publication was not the only change, so the snapshot must
    ///     not be settled.
    /// </summary>
    private static bool TryVerifyPublishedGenerations(
        OriginalArchiveIndex stored,
        LibraryRootSet publishedRoots,
        out string? reason
    )
    {
        LibraryMutationStamp baseStamp = stored.MutationStamp;
        if (baseStamp.Generations.Count == 0)
        {
            reason = LibraryMutationStamp.UnversionedSnapshotReason;
            return false;
        }

        IReadOnlyDictionary<string, long> current = LibraryMutationCoordinator
            .CaptureStamp(baseStamp.RootSet)
            .Generations;
        var publishedKeys = new HashSet<string>(
            publishedRoots.GateKeys,
            StringComparer.OrdinalIgnoreCase
        );
        foreach (KeyValuePair<string, long> pair in baseStamp.Generations)
        {
            if (!current.TryGetValue(pair.Key, out long currentVersion))
            {
                reason =
                    $"the mutation version of gate key '{pair.Key}' disappeared while settling the workspace slot";
                return false;
            }

            long expected = publishedKeys.Contains(pair.Key)
                ? unchecked(pair.Value + 1)
                : pair.Value;
            if (currentVersion != expected)
            {
                reason =
                    $"the mutation version of gate key '{pair.Key}' advanced from {pair.Value} to {currentVersion} while settling the workspace slot (expected {expected}); another mutation may have published";
                return false;
            }
        }

        reason = null;
        return true;
    }

    private bool FailClosed(string slotKey, OriginalArchiveIndex stored)
    {
        stored.Invalidate();
        _slots.Remove(slotKey);
        return false;
    }
}
