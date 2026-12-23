using System.Collections.Immutable;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// One original-archive path attributed to the chapter row that owns it. A chapter can contribute
/// several entries (its stored row path plus canonical title-derived paths), and several chapters
/// can conflict on one path; the index preserves every entry.
/// </summary>
public sealed record OriginalArchiveEntry(int ChapterId, string Path);

/// <summary>Result of querying an <see cref="OriginalArchiveIndex" /> for a same-or-alias entry.</summary>
internal enum OriginalAliasStatus
{
    NoMatch,
    Match,
    Unverifiable,
}

/// <summary>
/// Match result of <see cref="OriginalArchiveIndex.FindSameOrAliasPath" />, including the earliest
/// matching entry or the reason the index could not answer.
/// </summary>
internal sealed record OriginalAliasResult(
    OriginalAliasStatus Status,
    OriginalArchiveEntry? MatchedEntry = null,
    string? UnverifiableReason = null
);

/// <summary>
/// Library-wide conflict-aware index of original archive paths, used to decide whether a candidate
/// path may be treated as a chapter's own original or must be protected from an upscaled/auxiliary
/// mutation. Evaluation fails closed when the index is incomplete, stale, or cannot classify a path.
/// </summary>
public sealed class OriginalArchiveIndex
{
    /// <summary>
    /// Test-only hook invoked immediately before a successful evaluation returns
    /// <see cref="ArchiveMutationDecision.Proceed" />, so tests can simulate a concurrent
    /// invalidation of the snapshot between evaluation and the stale re-check. Null in production.
    /// Stored per instance so a test can install it on the index it evaluates without perturbing
    /// any other flow in the process.
    /// </summary>
    internal Action<OriginalArchiveIndex>? BeforeProceedCheck { get; set; }

    private readonly ImmutableDictionary<string, EntryBucket> _entriesByNormalizedPath;
    private readonly ImmutableDictionary<string, EntryBucket> _entriesByResolvedPath;
    private readonly ImmutableDictionary<string, EntryBucket> _entriesByResolvedPathIgnoreCase;
    private readonly ImmutableDictionary<int, EntryBucket> _entriesByChapter;
    private readonly ImmutableSortedSet<IndexedEntry> _fallbackEntries;
    private readonly int _entryCount;
    private readonly long _maxOrderBucket;
    private readonly string? _notRoot;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<string>>? _titlesByMangaId;
    private readonly IndexedState _state;
    private readonly LibraryMutationStamp _stamp;

    /// <summary>
    ///     Non-null only on a composite index produced by <see cref="Combine" />: the validated
    ///     children (first, then second) whose entries and candidate lookups the composite serves
    ///     lazily instead of rebuilding into its own <see cref="IndexedState" />. A composite carries
    ///     no library metadata, so the delta helpers refuse exactly like the rebuilt index did.
    /// </summary>
    private readonly OriginalArchiveIndex[]? _compositeChildren;

    /// <summary>
    ///     Identity of the storage this snapshot shares: the <see cref="IndexedState" /> for a
    ///     regular index, the children array for a composite. <see cref="SharesIndexStorageWith" />
    ///     compares tokens, so a clone (which shares both) matches while a composite never matches
    ///     its children.
    /// </summary>
    private readonly object _storageToken;

    private long _classifyPathIdentityCalls;
    private long _evaluationEntriesExamined;
    private long _resolvedEntryPathCalls;
    private long _entryOperations;
    private int _stale;

    // Serialises invalidation with stamp refresh/copy on this instance: a refresh checks
    // staleness, captures the stamp and creates the sharing copy inside one critical section, so
    // a concurrent Invalidate can never slip between the check and the copy and make the refresh
    // hand back the stale instance itself. Invalidate only takes this lock; nothing that holds
    // it reaches back into the coordinator's lock in the reverse order, so no deadlock exists.
    private readonly object _staleSync = new();

    private IReadOnlyList<OriginalArchiveEntry>? _materializedEntries;

    // Placeholder storage for composite indexes: a composite serves its children's entries and
    // never reads this state, but the field stays non-nullable for the sharing-copy paths.
    private static readonly IndexedState CompositePlaceholderState = new(
        ImmutableDictionary<string, EntryBucket>.Empty,
        ImmutableDictionary<string, EntryBucket>.Empty,
        ImmutableDictionary<string, EntryBucket>.Empty,
        ImmutableDictionary<int, EntryBucket>.Empty,
        ImmutableSortedSet<IndexedEntry>.Empty,
        EntryCount: 0,
        MaxOrderBucket: -1,
        NotRoot: null,
        TitlesByMangaId: null,
        IsComplete: true,
        FailureReason: null,
        ResolvedEntryPathCallCount: 0,
        EntryOperationsCount: 0
    );

    private OriginalArchiveIndex(
        IReadOnlyList<OriginalArchiveEntry> entries,
        bool isComplete,
        string? failureReason,
        string? notRoot = null,
        IReadOnlyDictionary<int, IReadOnlyList<string>>? titlesByMangaId = null,
        LibraryMutationStamp? mutationStamp = null
    )
        : this(
            CreateInitialState(entries, isComplete, failureReason, notRoot, titlesByMangaId),
            mutationStamp ?? LibraryMutationStamp.Empty
        ) { }

    private OriginalArchiveIndex(IndexedState state, LibraryMutationStamp stamp)
    {
        _state = state;
        _storageToken = state;
        _stamp = stamp;
        _entriesByNormalizedPath = state.EntriesByNormalizedPath;
        _entriesByResolvedPath = state.EntriesByResolvedPath;
        _entriesByResolvedPathIgnoreCase = state.EntriesByResolvedPathIgnoreCase;
        _entriesByChapter = state.EntriesByChapter;
        _fallbackEntries = state.FallbackEntries;
        _entryCount = state.EntryCount;
        _maxOrderBucket = state.MaxOrderBucket;
        _notRoot = state.NotRoot;
        _titlesByMangaId = state.TitlesByMangaId;
        IsComplete = state.IsComplete;
        FailureReason = state.FailureReason;
        _resolvedEntryPathCalls = state.ResolvedEntryPathCallCount;
        _entryOperations = state.EntryOperationsCount;
    }

    /// <summary>
    ///     Builds the composite index returned by <see cref="Combine" />: a complete snapshot over
    ///     the validated <paramref name="compositeChildren" /> (first, then second) carrying the
    ///     combined stamp. The composite performs no entry resolution or index building of its own;
    ///     <see cref="Entries" /> materializes lazily as the deduplicated union and every lookup
    ///     walks the children's entries in order. It carries no library metadata, so the delta
    ///     helpers refuse exactly like the rebuilt combined index did.
    /// </summary>
    private OriginalArchiveIndex(
        OriginalArchiveIndex[] compositeChildren,
        LibraryMutationStamp stamp
    )
    {
        _state = CompositePlaceholderState;
        _compositeChildren = compositeChildren;
        _storageToken = compositeChildren;
        _stamp = stamp;
        _entriesByNormalizedPath = ImmutableDictionary<string, EntryBucket>.Empty;
        _entriesByResolvedPath = ImmutableDictionary<string, EntryBucket>.Empty;
        _entriesByResolvedPathIgnoreCase = ImmutableDictionary<string, EntryBucket>.Empty;
        _entriesByChapter = ImmutableDictionary<int, EntryBucket>.Empty;
        _fallbackEntries = ImmutableSortedSet<IndexedEntry>.Empty;
        _entryCount = 0;
        _maxOrderBucket = -1;
        _notRoot = null;
        _titlesByMangaId = null;
        IsComplete = true;
        FailureReason = null;
        _resolvedEntryPathCalls = 0;
        _entryOperations = 0;
    }

    /// <summary>
    /// Per-gate-key mutation versions captured when this snapshot was loaded (empty for
    /// unversioned synthetic indexes). A boundary mutation compares this map with the current
    /// per-key versions so only completed epochs on this library's roots invalidate the snapshot.
    /// </summary>
    internal IReadOnlyDictionary<string, long> LibraryMutationVersions => _stamp.Generations;

    /// <summary>
    /// Non-blank, normalized library roots whose mutation versions were captured for this snapshot.
    /// Used to validate that a snapshot covers the roots it claims to protect, including when two
    /// snapshots are combined.
    /// </summary>
    internal IReadOnlyList<string> CapturedLibraryRoots => _stamp.RootSet.Roots;

    /// <summary>The immutable mutation stamp captured for this snapshot's roots.</summary>
    internal LibraryMutationStamp MutationStamp => _stamp;

    internal const string StaleIndexReason =
        "the original archive index is stale because the library changed after it was loaded";

    internal const string StaleLibraryMutationReason =
        LibraryMutationStamp.StaleLibraryMutationReason;

    internal const string UnversionedSnapshotReason =
        LibraryMutationStamp.UnversionedSnapshotReason;

    internal const string UncoveredSnapshotRootReason =
        LibraryMutationStamp.UncoveredSnapshotRootReason;

    internal const string MissingVersionedSnapshotReason =
        LibraryMutationStamp.MissingVersionedSnapshotReason;

    /// <summary>
    /// Returns null when this snapshot may authorize a mutation: it is complete, not explicitly
    /// stale, and every captured library mutation version still matches the gate. A version
    /// mismatch invalidates this snapshot and returns the canonical stale-mutation reason.
    /// </summary>
    public string? GetMutationStaleReason() => ResolveMutationStaleReason(out _);

    internal string? GetMutationStaleReason(out bool versionChanged) =>
        ResolveMutationStaleReason(out versionChanged);

    private string? ResolveMutationStaleReason(out bool versionChanged)
    {
        versionChanged = false;
        if (IsStale)
        {
            return StaleIndexReason;
        }

        if (!IsComplete)
        {
            return $"the original archive index is incomplete ({FailureReason ?? "unknown load failure"})";
        }

        string? reason = _stamp.GetCurrentRefusal(out versionChanged);
        if (reason is not null && versionChanged)
        {
            Invalidate();
        }

        return reason;
    }

    /// <summary>
    /// Central fail-closed validation for authorising a library mutation with this snapshot:
    /// rejects a null, stale, incomplete, unversioned or version-changed snapshot and one whose
    /// captured mutation versions do not cover every gate key of
    /// <paramref name="requiredLibraryRoots" />.
    /// </summary>
    internal bool ValidateVersionedForMutation(
        IEnumerable<string?> requiredLibraryRoots,
        out string? reason
    ) =>
        LibraryMutationValidation.TryValidateVersionedSnapshot(
            this,
            requiredLibraryRoots,
            out reason
        );

    /// <summary>
    /// Static form of <see cref="ValidateVersionedForMutation" /> for callers holding nullable
    /// snapshots. Returns false and a canonical failure reason when the snapshot cannot authorize
    /// a mutation.
    /// </summary>
    internal static bool TryValidateVersionedSnapshot(
        OriginalArchiveIndex? snapshot,
        IEnumerable<string?> requiredLibraryRoots,
        out string? reason
    ) =>
        LibraryMutationValidation.TryValidateVersionedSnapshot(
            snapshot,
            requiredLibraryRoots,
            out reason
        );

    internal static string? ValidateVersionedSnapshot(
        OriginalArchiveIndex? snapshot,
        IEnumerable<string?> requiredLibraryRoots
    ) =>
        LibraryMutationValidation.TryValidateVersionedSnapshot(
            snapshot,
            requiredLibraryRoots,
            out string? reason
        )
            ? null
            : reason;

    /// <summary>
    /// Returns true when <see cref="GetMutationStaleReason" /> is null; otherwise logs the refusal
    /// reason as a warning and returns false.
    /// </summary>
    public bool EnsureCurrentForMutation(ILogger logger, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(logger);
        reason = GetMutationStaleReason();
        if (reason is null)
        {
            return true;
        }

        logger.LogWarning("Refusing archive mutation: {Reason}.", reason);
        return false;
    }

    /// <summary>
    /// Internal-only seam for a caller that holds the library mutation gate and has just applied
    /// its own mutation deltas to this snapshot: captures a fresh stamp for <paramref name="libraryRoots" />
    /// and returns a new index sharing this index's entry storage but carrying the new stamp, so its
    /// own under-gate snapshot stays current. Never exposed publicly; never mutates this instance.
    /// </summary>
    internal OriginalArchiveIndex? RefreshMutationVersionBaseline(LibraryRootSet libraryRoots)
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        if (libraryRoots.IsEmpty)
        {
            return null;
        }

        // The staleness re-check, stamp capture and copy creation are one critical section, so
        // this never returns this instance or a copy of a snapshot invalidated mid-refresh: a
        // concurrent Invalidate either lands before the re-check (this returns null) or after
        // the copy was built (the copy starts non-stale). CaptureStamp takes the coordinator's
        // lock inside _staleSync; no code path takes the coordinator lock and then _staleSync,
        // so this ordering cannot deadlock.
        lock (_staleSync)
        {
            if (IsStale || !IsComplete)
            {
                return null;
            }

            LibraryMutationStamp stamp = LibraryMutationCoordinator.CaptureStamp(libraryRoots);
            if (!stamp.IsVersioned)
            {
                return null;
            }

            OriginalArchiveIndex refreshed = CreateCopyWithStampLocked(stamp);
            return refreshed;
        }
    }

    /// <summary>
    /// Compatibility overload resolving <paramref name="libraryRoots" /> once through
    /// <see cref="LibraryRootSet.Create" />; see
    /// <see cref="RefreshMutationVersionBaseline(LibraryRootSet)" />. Returns null for null roots.
    /// </summary>
    internal OriginalArchiveIndex? RefreshMutationVersionBaseline(
        IEnumerable<string?>? libraryRoots
    )
    {
        if (libraryRoots is null)
        {
            return null;
        }

        return RefreshMutationVersionBaseline(LibraryRootSet.Create(libraryRoots));
    }

    /// <summary>
    /// Returns a new index sharing this index's exact entry storage and counters but carrying
    /// <paramref name="stamp" /> instead of this index's stamp. Returns <c>this</c> unchanged when
    /// this index is stale or incomplete so a stale snapshot is never resurrected; the new instance
    /// always starts non-stale.
    /// </summary>
    internal OriginalArchiveIndex WithStamp(LibraryMutationStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        lock (_staleSync)
        {
            if (IsStale || !IsComplete)
            {
                return this;
            }

            return CreateCopyWithStampLocked(stamp);
        }
    }

    /// <summary>
    /// Builds the sharing copy under <see cref="_staleSync" />: the caller has verified this
    /// instance is current and complete. The copy shares this index's entry storage and counters
    /// but carries <paramref name="stamp" /> instead of this index's stamp, and always starts
    /// non-stale.
    /// </summary>
    private OriginalArchiveIndex CreateCopyWithStampLocked(LibraryMutationStamp stamp)
    {
        // A composite copy keeps its composite nature: it shares the same children array (and
        // therefore the same entries and staleness propagation) with the new stamp.
        OriginalArchiveIndex copy = _compositeChildren is OriginalArchiveIndex[] children
            ? new OriginalArchiveIndex(children, stamp)
            : new OriginalArchiveIndex(_state, stamp);
        copy._classifyPathIdentityCalls = Interlocked.Read(ref _classifyPathIdentityCalls);
        copy._evaluationEntriesExamined = Interlocked.Read(ref _evaluationEntriesExamined);
        copy._resolvedEntryPathCalls = Volatile.Read(ref _resolvedEntryPathCalls);
        copy._entryOperations = Volatile.Read(ref _entryOperations);
        // Share the materialized entry list when one exists so a structural-sharing baseline
        // refresh never re-materializes (and never returns a different Entries reference).
        copy._materializedEntries = Volatile.Read(ref _materializedEntries);
        return copy;
    }

    /// <summary>
    /// Returns an O(1) sharing copy of this snapshot: the entry storage (or, for a composite, the
    /// children array), stamp, library metadata, counters and any materialized entries are shared,
    /// and the staleness flag is copied so a stale snapshot is never resurrected. Invalidating
    /// either instance leaves the other instance's own flag untouched; a composite clone shares the
    /// same children and keeps its composite nature.
    /// </summary>
    internal OriginalArchiveIndex Clone()
    {
        lock (_staleSync)
        {
            OriginalArchiveIndex clone = _compositeChildren is OriginalArchiveIndex[] children
                ? new OriginalArchiveIndex(children, _stamp)
                : new OriginalArchiveIndex(_state, _stamp);
            clone._classifyPathIdentityCalls = Interlocked.Read(ref _classifyPathIdentityCalls);
            clone._evaluationEntriesExamined = Interlocked.Read(ref _evaluationEntriesExamined);
            clone._resolvedEntryPathCalls = Volatile.Read(ref _resolvedEntryPathCalls);
            clone._entryOperations = Volatile.Read(ref _entryOperations);
            clone._materializedEntries = Volatile.Read(ref _materializedEntries);
            if (IsStale)
            {
                clone.Invalidate();
            }

            return clone;
        }
    }

    /// <summary>
    /// True when this index shares its entry storage with <paramref name="other" />: the same
    /// <see cref="IndexedState" /> for regular indexes, or the same children array for composites
    /// (which a <see cref="Clone" /> shares but which never matches their own children).
    /// </summary>
    internal bool SharesIndexStorageWith(OriginalArchiveIndex other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return ReferenceEquals(_storageToken, other._storageToken);
    }

    /// <summary>
    /// Compatibility projection: summed captured version, or -1 for an unversioned snapshot.
    /// Validation uses <see cref="LibraryMutationVersions" /> directly.
    /// </summary>
    internal long LibraryMutationVersion =>
        LibraryMutationVersions.Count == 0 ? -1 : LibraryMutationVersions.Values.Sum();

    /// <summary>Test-only counter of full path-identity classifications done by this index.</summary>
    internal long ClassifyPathIdentityCallCount => Interlocked.Read(ref _classifyPathIdentityCalls);

    /// <summary>Test-only counter of entries examined during evaluation queries on this index.</summary>
    internal long EvaluationEntriesExaminedCount =>
        Interlocked.Read(ref _evaluationEntriesExamined);

    /// <summary>Test-only counter of entry paths normalized and physically resolved by this index.</summary>
    internal long ResolvedEntryPathCallCount => Volatile.Read(ref _resolvedEntryPathCalls);

    /// <summary>Test-only counter of entries added, removed or indexed for this snapshot.</summary>
    internal long IndexedEntryOperationsCount => Volatile.Read(ref _entryOperations);

    private static IndexedState CreateInitialState(
        IReadOnlyList<OriginalArchiveEntry> entries,
        bool isComplete,
        string? failureReason,
        string? notRoot,
        IReadOnlyDictionary<int, IReadOnlyList<string>>? titlesByMangaId
    )
    {
        var byNormalized = ImmutableDictionary.CreateBuilder<string, EntryBucket>(
            StringComparer.Ordinal
        );
        var byResolved = ImmutableDictionary.CreateBuilder<string, EntryBucket>(
            StringComparer.Ordinal
        );
        var byResolvedIgnoreCase = ImmutableDictionary.CreateBuilder<string, EntryBucket>(
            StringComparer.OrdinalIgnoreCase
        );
        var byChapter = ImmutableDictionary.CreateBuilder<int, EntryBucket>();
        ImmutableSortedSet<IndexedEntry> fallbackEntries = ImmutableSortedSet<IndexedEntry>.Empty;
        long resolvedEntryPathCalls = 0;

        // One resolution context per build: every entry under the same directories shares the
        // memoized directory prefixes, so the build probes O(distinct directories + entries)
        // filesystem links instead of O(entries × depth). The context is build-scoped and never
        // stored on the index.
        var resolutionContext = new PathResolutionContext();

        for (int index = 0; index < entries.Count; index++)
        {
            resolvedEntryPathCalls++;
            var order = new OrderKey(index, 0);
            IndexedEntry indexed = ResolveEntry(entries[index], order, resolutionContext);
            AddBucketEntry(byChapter, indexed.Entry.ChapterId, indexed);
            if (indexed.ResolvedPath is string resolvedPath)
            {
                AddBucketEntry(byNormalized, indexed.NormalizedPath!, indexed);
                AddBucketEntry(byResolved, resolvedPath, indexed);
                AddBucketEntry(byResolvedIgnoreCase, resolvedPath, indexed);
            }
            else
            {
                fallbackEntries = fallbackEntries.Add(indexed);
            }
        }

        return new IndexedState(
            byNormalized.ToImmutable(),
            byResolved.ToImmutable(),
            byResolvedIgnoreCase.ToImmutable(),
            byChapter.ToImmutable(),
            fallbackEntries,
            EntryCount: entries.Count,
            MaxOrderBucket: entries.Count - 1,
            NotRoot: notRoot,
            TitlesByMangaId: titlesByMangaId,
            IsComplete: isComplete,
            FailureReason: failureReason,
            ResolvedEntryPathCallCount: resolvedEntryPathCalls,
            EntryOperationsCount: entries.Count
        );
    }

    private static IndexedEntry ResolveEntry(
        OriginalArchiveEntry entry,
        OrderKey order,
        PathResolutionContext? resolutionContext = null
    )
    {
        string? entryPath = entry.Path;
        if (
            string.IsNullOrWhiteSpace(entryPath)
            || !PhysicalPathResolver.TryNormalizeFullPath(entryPath, out string normalized)
        )
        {
            return new IndexedEntry(order, entry, NormalizedPath: null, ResolvedPath: null);
        }

        if (
            !PhysicalPathResolver.TryResolvePhysicalPath(
                entryPath,
                resolutionContext,
                out string resolved
            )
        )
        {
            return new IndexedEntry(order, entry, NormalizedPath: normalized, ResolvedPath: null);
        }

        return new IndexedEntry(order, entry, normalized, resolved);
    }

    private static void AddBucketEntry<TKey>(
        ImmutableDictionary<TKey, EntryBucket>.Builder builder,
        TKey key,
        IndexedEntry entry
    )
        where TKey : notnull
    {
        EntryBucket bucket = builder.TryGetValue(key, out EntryBucket existing)
            ? existing
            : EntryBucket.Empty;
        builder[key] = bucket.Add(entry);
    }

    private static ImmutableDictionary<TKey, EntryBucket> AddBucketEntry<TKey>(
        ImmutableDictionary<TKey, EntryBucket> buckets,
        TKey key,
        IndexedEntry entry
    )
        where TKey : notnull
    {
        EntryBucket bucket = buckets.TryGetValue(key, out EntryBucket existing)
            ? existing
            : EntryBucket.Empty;
        return buckets.SetItem(key, bucket.Add(entry));
    }

    private static ImmutableDictionary<TKey, EntryBucket> RemoveBucketEntry<TKey>(
        ImmutableDictionary<TKey, EntryBucket> buckets,
        TKey key,
        IndexedEntry entry
    )
        where TKey : notnull
    {
        if (!buckets.TryGetValue(key, out EntryBucket bucket))
        {
            return buckets;
        }

        EntryBucket updated = bucket.Remove(entry);
        return updated.IsEmpty ? buckets.Remove(key) : buckets.SetItem(key, updated);
    }

    /// <summary>
    /// All recorded original archive paths, including conflicting entries. A composite materializes
    /// lazily on first access as the deduplicated union of its children's entries (first child's
    /// entries first, skipping duplicate <c>(ChapterId, Path)</c> pairs), preserving the order the
    /// rebuilt combined index would have produced; the result is cached and shared with clones.
    /// </summary>
    public IReadOnlyList<OriginalArchiveEntry> Entries
    {
        get
        {
            IReadOnlyList<OriginalArchiveEntry>? cached = Volatile.Read(ref _materializedEntries);
            if (cached is not null)
            {
                return cached;
            }

            if (_compositeChildren is OriginalArchiveIndex[] children)
            {
                IReadOnlyList<OriginalArchiveEntry> compositeEntries = BuildCompositeEntries(
                    children
                );
                IReadOnlyList<OriginalArchiveEntry>? prior = Interlocked.CompareExchange(
                    ref _materializedEntries,
                    compositeEntries,
                    comparand: null
                );
                return prior ?? compositeEntries;
            }

            var orderedIndexedEntries = new List<IndexedEntry>(_entryCount);
            foreach (EntryBucket bucket in _entriesByChapter.Values)
            {
                foreach (IndexedEntry indexed in bucket.Enumerate())
                {
                    orderedIndexedEntries.Add(indexed);
                }
            }

            orderedIndexedEntries.Sort(static (left, right) => left.Order.CompareTo(right.Order));
            var materialized = new OriginalArchiveEntry[orderedIndexedEntries.Count];
            for (int index = 0; index < materialized.Length; index++)
            {
                materialized[index] = orderedIndexedEntries[index].Entry;
            }

            IReadOnlyList<OriginalArchiveEntry>? existing = Interlocked.CompareExchange(
                ref _materializedEntries,
                materialized,
                comparand: null
            );
            return existing ?? materialized;
        }
    }

    // Deduplicated union of the flattened children's entries in child order: the first child's
    // entries are kept in full (matching Combine's old first-then-second list), every later child
    // contributes only entries whose (ChapterId, Path) pair was not seen before.
    private static IReadOnlyList<OriginalArchiveEntry> BuildCompositeEntries(
        OriginalArchiveIndex[] children
    )
    {
        var entries = new List<OriginalArchiveEntry>();
        var seen = new HashSet<(int ChapterId, string Path)>();
        bool firstChild = true;
        foreach (OriginalArchiveIndex child in FlattenCompositeChildren(children))
        {
            foreach (OriginalArchiveEntry entry in child.Entries)
            {
                if (firstChild)
                {
                    seen.Add((entry.ChapterId, entry.Path));
                    entries.Add(entry);
                }
                else if (seen.Add((entry.ChapterId, entry.Path)))
                {
                    entries.Add(entry);
                }
            }

            firstChild = false;
        }

        return entries;
    }

    // Expands composite children recursively so entry materialization and candidate lookup walk
    // the same leaf order the rebuilt combined index would have used (first child's leaves, then
    // second child's leaves).
    private static IEnumerable<OriginalArchiveIndex> FlattenCompositeChildren(
        OriginalArchiveIndex[] children
    )
    {
        foreach (OriginalArchiveIndex child in children)
        {
            if (child._compositeChildren is OriginalArchiveIndex[] nested)
            {
                foreach (OriginalArchiveIndex flattened in FlattenCompositeChildren(nested))
                {
                    yield return flattened;
                }
            }
            else
            {
                yield return child;
            }
        }
    }

    /// <summary>
    /// Entry count reported in Proceed reasons: this snapshot's entry count, or — for a composite —
    /// the deduplicated union of its children's entries (materialized once, then cached), which is
    /// exactly the count the rebuilt combined index reported.
    /// </summary>
    private int ReportedEntryCount => _compositeChildren is null ? _entryCount : Entries.Count;

    /// <summary>False when the library graph could not be loaded completely; evaluation refuses.</summary>
    public bool IsComplete { get; }

    /// <summary>Why the index is incomplete, for logs and refusal reasons.</summary>
    public string? FailureReason { get; }

    /// <summary>
    /// True after <see cref="Invalidate" />; evaluation refuses a stale index. A composite is stale
    /// when its own flag is set or any child is stale, so invalidating a child fails the composite
    /// closed while <see cref="Invalidate" /> on either instance only ever marks that instance.
    /// </summary>
    public bool IsStale
    {
        get
        {
            if (Volatile.Read(ref _stale) != 0)
            {
                return true;
            }

            if (_compositeChildren is OriginalArchiveIndex[] children)
            {
                foreach (OriginalArchiveIndex child in children)
                {
                    if (child.IsStale)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Marks the index stale after an operation changed files/a chapter graph the index was built
    /// from. A caller that still needs to evaluate must load a fresh index. Idempotent; serialised
    /// with stamp refresh/copy on <see cref="_staleSync" /> so a refresh can never observe this
    /// instance as current and then hand it back.
    /// </summary>
    public void Invalidate()
    {
        lock (_staleSync)
        {
            Volatile.Write(ref _stale, 1);
        }
    }

    /// <summary>
    /// Builds an index of every recorded original archive path in <paramref name="library" />:
    /// each chapter's persisted row path (<c>libraryRoot + RelativePath</c>) and every canonical
    /// title-derived path (<c>ChapterArchivePath.Relative(title, FileName)</c>) for the primary and
    /// alternative titles. On any load/root failure returns an index marked incomplete so callers
    /// fail closed instead of receiving an empty complete index that would permit deletion.
    /// </summary>
    public static Task<OriginalArchiveIndex> LoadForLibraryAsync(
        ApplicationDbContext dbContext,
        Library library,
        CancellationToken cancellationToken = default
    ) =>
        LoadForLibraryCoreAsync(
            dbContext,
            library,
            preloadedLibraryMangas: null,
            cancellationToken
        );

    /// <summary>
    /// Internal overload reusing a scan-cached, no-tracking library manga graph (with
    /// <c>OtherTitles</c> loaded) so the index and the scan share one library-graph query.
    /// </summary>
    internal static Task<OriginalArchiveIndex> LoadForLibraryAsync(
        ApplicationDbContext dbContext,
        Library library,
        IReadOnlyList<Manga> preloadedLibraryMangas,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(preloadedLibraryMangas);
        return LoadForLibraryCoreAsync(
            dbContext,
            library,
            preloadedLibraryMangas,
            cancellationToken
        );
    }

    /// <summary>
    /// Internal overload building the index from a preloaded library graph together with the
    /// mutation stamp captured before that graph was read, so the graph rows and the version
    /// baseline cannot diverge across a concurrent publication. Callers must verify the supplied
    /// stamp is still current after the build and fail closed when it advanced.
    /// </summary>
    internal static Task<OriginalArchiveIndex> LoadForLibraryAsync(
        ApplicationDbContext dbContext,
        Library library,
        IReadOnlyList<Manga> preloadedLibraryMangas,
        LibraryMutationStamp suppliedMutationStamp,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(preloadedLibraryMangas);
        ArgumentNullException.ThrowIfNull(suppliedMutationStamp);
        return LoadForLibraryCoreAsync(
            dbContext,
            library,
            preloadedLibraryMangas,
            cancellationToken,
            suppliedMutationStamp
        );
    }

    /// <summary>
    ///     Same result and failure semantics as <see cref="LoadForLibraryAsync" />, but all EF
    ///     queries run on the caller's synchronization context/thread and only the pure CPU-heavy
    ///     index construction (entry path building and physical-path resolution) runs off-circuit
    ///     through <c>Task.Run</c>. The scoped <see cref="ApplicationDbContext" />
    ///     is never touched inside the off-circuit build, so a Blazor circuit can stay interactive
    ///     without concurrent DbContext use.
    /// </summary>
    internal static async Task<OriginalArchiveIndex> LoadForLibraryWithOffCircuitBuildAsync(
        ApplicationDbContext dbContext,
        Library library,
        CancellationToken cancellationToken = default
    )
    {
        OriginalArchiveIndex? invalidInput = ValidateLoadInputs(
            dbContext,
            library,
            out string notRoot
        );
        if (invalidInput is not null)
        {
            return invalidInput;
        }

        LibraryRootSet libraryRoots = LibraryRootSet.Create([notRoot, library.UpscaledLibraryPath]);
        LibraryMutationStamp mutationStamp = LibraryMutationCoordinator.CaptureStamp(libraryRoots);
        (LoadedLibraryArchiveData? data, OriginalArchiveIndex? incomplete) =
            await LoadLibraryArchiveDataAsync(
                dbContext,
                library,
                preloadedLibraryMangas: null,
                notRoot,
                mutationStamp,
                cancellationToken
            );
        if (data is null)
        {
            return incomplete!;
        }

        try
        {
            return await Task.Run(() => BuildLoadedIndex(data), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Incomplete(
                $"could not load original archive paths for library {library.Id}: {ex.Message}"
            );
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        ApplicationDbContext,
        Action
    > AfterMutationStampCapturedHooks = new();

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        ApplicationDbContext,
        Action
    > BeforeMutationStampCapturedHooks = new();

    /// <summary>
    ///     Test-only hook invoked after a direct library index load captures its mutation stamp and
    ///     before it queries the database, so a test can deterministically publish a mutation inside
    ///     that window without perturbing other database contexts. Pass null to clear it.
    /// </summary>
    internal static void SetAfterMutationStampCapturedHookForTests(
        ApplicationDbContext dbContext,
        Action? hook
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        AfterMutationStampCapturedHooks.Remove(dbContext);
        if (hook is not null)
        {
            AfterMutationStampCapturedHooks.Add(dbContext, hook);
        }
    }

    /// <summary>
    ///     Test-only hook invoked immediately before a direct library index load captures its
    ///     mutation stamp, so a test can deterministically commit a row/root change between the
    ///     caller's pre-load resolve and the stamp capture (the exact window the two-phase resolve
    ///     protects). Never invoked when a mutation stamp is supplied by the caller. Pass null to
    ///     clear it.
    /// </summary>
    internal static void SetBeforeMutationStampCapturedHookForTests(
        ApplicationDbContext dbContext,
        Action? hook
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        BeforeMutationStampCapturedHooks.Remove(dbContext);
        if (hook is not null)
        {
            BeforeMutationStampCapturedHooks.Add(dbContext, hook);
        }
    }

    private static async Task<OriginalArchiveIndex> LoadForLibraryCoreAsync(
        ApplicationDbContext dbContext,
        Library library,
        IReadOnlyList<Manga>? preloadedLibraryMangas,
        CancellationToken cancellationToken,
        LibraryMutationStamp? suppliedMutationStamp = null
    )
    {
        OriginalArchiveIndex? invalidInput = ValidateLoadInputs(
            dbContext,
            library,
            out string notRoot
        );
        if (invalidInput is not null)
        {
            return invalidInput;
        }

        LibraryRootSet libraryRoots = LibraryRootSet.Create([notRoot, library.UpscaledLibraryPath]);
        LibraryMutationStamp mutationStamp;
        if (suppliedMutationStamp is null)
        {
            if (
                BeforeMutationStampCapturedHooks.TryGetValue(
                    dbContext,
                    out Action? beforeStampCapturedHook
                )
            )
            {
                beforeStampCapturedHook();
            }

            mutationStamp = LibraryMutationCoordinator.CaptureStamp(libraryRoots);
            if (
                AfterMutationStampCapturedHooks.TryGetValue(
                    dbContext,
                    out Action? afterStampCapturedHook
                )
            )
            {
                afterStampCapturedHook();
            }
        }
        else
        {
            mutationStamp = suppliedMutationStamp;
        }
        (LoadedLibraryArchiveData? data, OriginalArchiveIndex? incomplete) =
            await LoadLibraryArchiveDataAsync(
                dbContext,
                library,
                preloadedLibraryMangas,
                notRoot,
                mutationStamp,
                cancellationToken
            );
        if (data is null)
        {
            return incomplete!;
        }

        try
        {
            return BuildLoadedIndex(data);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Incomplete(
                $"could not load original archive paths for library {library.Id}: {ex.Message}"
            );
        }
    }

    private static OriginalArchiveIndex? ValidateLoadInputs(
        ApplicationDbContext dbContext,
        Library library,
        out string notRoot
    )
    {
        notRoot = string.Empty;
        if (dbContext is null)
        {
            return Incomplete("the database context is null");
        }

        if (library is null)
        {
            return Incomplete("the library is null");
        }

        string candidateNotRoot = library.NotUpscaledLibraryPath;
        if (string.IsNullOrWhiteSpace(candidateNotRoot))
        {
            return Incomplete("the library's not-upscaled root is not configured");
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(candidateNotRoot, out _))
        {
            return Incomplete(
                $"the library's not-upscaled root '{candidateNotRoot}' is not a valid file system path"
            );
        }

        if (library.Id == 0)
        {
            return Incomplete("the library has no persisted identity to load original paths for");
        }

        notRoot = candidateNotRoot;
        return null;
    }

    private static async Task<(
        LoadedLibraryArchiveData? Data,
        OriginalArchiveIndex? IncompleteIndex
    )> LoadLibraryArchiveDataAsync(
        ApplicationDbContext dbContext,
        Library library,
        IReadOnlyList<Manga>? preloadedLibraryMangas,
        string notRoot,
        LibraryMutationStamp mutationStamp,
        CancellationToken cancellationToken
    )
    {
        try
        {
            IReadOnlyList<Manga> libraryMangas = preloadedLibraryMangas
                ?? await dbContext
                    .MangaSeries.Include(m => m.OtherTitles)
                    .AsNoTracking()
                    .Where(m => m.LibraryId == library.Id)
                    .ToListAsync(cancellationToken);
            List<int> mangaIds = libraryMangas.Select(m => m.Id).ToList();
            var storedAlternativeTitles = new List<(int MangaId, string Title)>();
            if (mangaIds.Count > 0)
            {
                var loadedStoredTitles = await dbContext
                    .MangaAlternativeTitles.AsNoTracking()
                    .Where(t => mangaIds.Contains(t.MangaId))
                    .Select(t => new { t.MangaId, t.Title })
                    .ToListAsync(cancellationToken);
                foreach (var storedTitle in loadedStoredTitles)
                {
                    storedAlternativeTitles.Add((storedTitle.MangaId, storedTitle.Title));
                }
            }

            var titlesByMangaId = new Dictionary<int, List<string>>();
            foreach (Manga manga in libraryMangas)
            {
                var titles = new List<string>();
                EnumerateMangaTitles(manga, titles);
                titlesByMangaId[manga.Id] = titles;
            }

            foreach ((int mangaId, string title) in storedAlternativeTitles)
            {
                if (string.IsNullOrEmpty(title))
                {
                    continue;
                }

                if (!titlesByMangaId.TryGetValue(mangaId, out List<string>? titles))
                {
                    titles = [];
                    titlesByMangaId[mangaId] = titles;
                }

                if (!titles.Contains(title, StringComparer.Ordinal))
                {
                    titles.Add(title);
                }
            }

            Dictionary<int, IReadOnlyList<string>> storedTitlesByMangaId =
                titlesByMangaId.ToDictionary(
                    pair => pair.Key,
                    pair => (IReadOnlyList<string>)pair.Value.ToArray()
                );

            List<ChapterRow> chapterRows = await dbContext
                .Chapters.AsNoTracking()
                .Where(c => c.Manga.LibraryId == library.Id)
                .Select(c => new ChapterRow(c.Id, c.MangaId, c.RelativePath, c.FileName))
                .ToListAsync(cancellationToken);

            return (
                new LoadedLibraryArchiveData(
                    notRoot,
                    storedTitlesByMangaId,
                    chapterRows,
                    mutationStamp
                ),
                null
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (
                null,
                Incomplete(
                    $"could not load original archive paths for library {library.Id}: {ex.Message}"
                )
            );
        }
    }

    private static OriginalArchiveIndex BuildLoadedIndex(LoadedLibraryArchiveData data)
    {
        List<OriginalArchiveEntry> entries = BuildEntries(
            data.NotRoot,
            data.TitlesByMangaId,
            data.ChapterRows
        );
        return new OriginalArchiveIndex(
            entries,
            isComplete: true,
            failureReason: null,
            notRoot: data.NotRoot,
            titlesByMangaId: data.TitlesByMangaId,
            mutationStamp: data.MutationStamp
        );
    }

    private sealed record LoadedLibraryArchiveData(
        string NotRoot,
        IReadOnlyDictionary<int, IReadOnlyList<string>> TitlesByMangaId,
        List<ChapterRow> ChapterRows,
        LibraryMutationStamp MutationStamp
    );

    /// <summary>
    /// Fallback index for direct helper/unit tests when only the chapter graph exists. Includes the
    /// chapter's own row path and (when a library root and title are configured) its canonical
    /// title-derived paths. Complete only when the chapter's own original path can be resolved;
    /// otherwise incomplete so evaluation refuses.
    /// </summary>
    public static OriginalArchiveIndex FromSingleChapter(
        Chapter chapter,
        string? libraryRoot = null
    )
    {
        if (chapter is null)
        {
            return Incomplete("the chapter is null");
        }

        string? root = libraryRoot ?? chapter.Manga?.Library?.NotUpscaledLibraryPath;
        if (string.IsNullOrWhiteSpace(root))
        {
            return Incomplete("no not-upscaled library root is available for the chapter");
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot))
        {
            return Incomplete($"the not-upscaled library root '{root}' is not a valid path");
        }

        if (string.IsNullOrWhiteSpace(chapter.RelativePath))
        {
            return Incomplete("the chapter has no stored relative path for its original archive");
        }

        LibraryRootSet libraryRoots = LibraryRootSet.Create([
            normalizedRoot,
            chapter.Manga?.Library?.UpscaledLibraryPath,
        ]);
        LibraryMutationStamp mutationStamp = LibraryMutationCoordinator.CaptureStamp(libraryRoots);
        string rowPath;
        try
        {
            rowPath = Path.Combine(normalizedRoot, chapter.RelativePath);
        }
        catch (Exception ex)
        {
            return Incomplete(
                $"the chapter's original archive path could not be constructed: {ex.Message}"
            );
        }

        if (!PhysicalPathResolver.TryResolvePhysicalPath(rowPath, out _))
        {
            return Incomplete(
                $"the chapter's original archive path '{rowPath}' could not be resolved"
            );
        }

        var entries = new List<OriginalArchiveEntry> { new(chapter.Id, rowPath) };
        var seenPaths = new HashSet<string>(StringComparer.Ordinal) { rowPath };
        Manga? manga = chapter.Manga;
        IReadOnlyDictionary<int, IReadOnlyList<string>>? titlesByMangaId = null;
        if (manga is not null)
        {
            var titles = new List<string>();
            if (
                !string.IsNullOrWhiteSpace(chapter.FileName)
                && !string.IsNullOrWhiteSpace(manga.PrimaryTitle)
            )
            {
                EnumerateMangaTitles(manga, titles);
            }

            IReadOnlyList<string> titleSnapshot = titles.ToArray();
            var storedTitles = new Dictionary<int, IReadOnlyList<string>>();
            storedTitles[manga.Id] = titleSnapshot;
            storedTitles[chapter.MangaId] = titleSnapshot;
            titlesByMangaId = storedTitles;

            foreach (string title in titleSnapshot)
            {
                try
                {
                    string canonical = Path.Combine(
                        normalizedRoot,
                        ChapterArchivePath.Relative(title, chapter.FileName)
                    );
                    if (seenPaths.Add(canonical))
                    {
                        entries.Add(new OriginalArchiveEntry(chapter.Id, canonical));
                    }
                }
                catch
                {
                    // An unconstructable canonical path cannot identify a real archive.
                }
            }
        }

        return new OriginalArchiveIndex(
            entries,
            isComplete: true,
            failureReason: null,
            notRoot: normalizedRoot,
            titlesByMangaId: titlesByMangaId,
            mutationStamp: mutationStamp
        );
    }

    /// <summary>
    /// Builds an index from explicit entries (mostly for tests). Without
    /// <paramref name="libraryRoots" /> the snapshot carries an empty mutation-version map, which
    /// production boundary/session APIs refuse because it cannot detect a completed library
    /// mutation; pass the owning roots to capture their current versions.
    /// </summary>
    public static OriginalArchiveIndex FromEntries(
        IEnumerable<OriginalArchiveEntry> entries,
        bool isComplete = true,
        string? failureReason = null,
        IEnumerable<string?>? libraryRoots = null
    )
    {
        ArgumentNullException.ThrowIfNull(entries);
        LibraryRootSet rootSet = LibraryRootSet.Create(libraryRoots ?? []);
        LibraryMutationStamp mutationStamp = LibraryMutationCoordinator.CaptureStamp(rootSet);
        return new OriginalArchiveIndex(
            entries.ToList(),
            isComplete,
            isComplete
                ? failureReason
                : failureReason ?? "the original archive index is incomplete",
            mutationStamp: mutationStamp
        );
    }

    /// <summary>
    /// Returns a complete snapshot with the supplied entries and the same immutable mutation stamp
    /// as this index, so refreshing derived entries retains stale-snapshot protection.
    /// </summary>
    public OriginalArchiveIndex WithEntries(IEnumerable<OriginalArchiveEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return new OriginalArchiveIndex(
            entries.ToList(),
            isComplete: IsComplete,
            failureReason: FailureReason,
            notRoot: _notRoot,
            titlesByMangaId: _titlesByMangaId,
            mutationStamp: _stamp
        );
    }

    /// <summary>
    /// Combines two original-archive indexes into one covering every entry of both, for operations
    /// whose source archive lives under another library's root than the chapter's current library.
    /// Fails closed with an incomplete index when either input is null, incomplete, stale,
    /// unversioned, cannot be validated for its captured roots, or carries a different mutation
    /// version for a shared gate key. The combined snapshot carries the union of both inputs' roots
    /// (plus <paramref name="requiredLibraryRoots" /> when supplied) and is refused when its
    /// captured versions do not cover all of them. On success the result is a composite over the
    /// validated children rather than a rebuilt index: it performs no path resolutions or
    /// entry-index building, materializes <see cref="Entries" /> lazily as the deduplicated
    /// first-then-second union, and evaluates/looks up across the children's entries in order.
    /// </summary>
    public static OriginalArchiveIndex Combine(
        OriginalArchiveIndex? first,
        OriginalArchiveIndex? second,
        IEnumerable<string?>? requiredLibraryRoots = null
    )
    {
        if (first is null)
        {
            return Incomplete("the first original archive index is null");
        }

        if (second is null)
        {
            return Incomplete("the second original archive index is null");
        }

        if (!first.IsComplete)
        {
            return Incomplete(
                $"the first original archive index is incomplete ({first.FailureReason ?? "unknown"})"
            );
        }

        if (!second.IsComplete)
        {
            return Incomplete(
                $"the second original archive index is incomplete ({second.FailureReason ?? "unknown"})"
            );
        }

        if (first.IsStale)
        {
            return Incomplete("the first original archive index is stale");
        }

        if (second.IsStale)
        {
            return Incomplete("the second original archive index is stale");
        }

        if (!first.MutationStamp.IsVersioned)
        {
            return Incomplete(
                $"the first original archive index cannot authorize a combined mutation: {UnversionedSnapshotReason}"
            );
        }

        if (!second.MutationStamp.IsVersioned)
        {
            return Incomplete(
                $"the second original archive index cannot authorize a combined mutation: {UnversionedSnapshotReason}"
            );
        }

        if (
            !LibraryMutationStamp.TryMergeGenerations(
                first.MutationStamp.Generations,
                second.MutationStamp.Generations,
                out IReadOnlyDictionary<string, long>? merged,
                out string? conflictFailure
            )
        )
        {
            return Incomplete(conflictFailure!);
        }

        if (
            !LibraryMutationValidation.TryValidateVersionedSnapshot(
                first,
                first.MutationStamp.RootSet,
                out string? firstFailure
            )
        )
        {
            return Incomplete(
                $"the first original archive index cannot be combined: {firstFailure}"
            );
        }

        if (
            !LibraryMutationValidation.TryValidateVersionedSnapshot(
                second,
                second.MutationStamp.RootSet,
                out string? secondFailure
            )
        )
        {
            return Incomplete(
                $"the second original archive index cannot be combined: {secondFailure}"
            );
        }

        LibraryRootSet combinedRoots = LibraryRootSet.Union(
            first.MutationStamp.RootSet,
            second.MutationStamp.RootSet,
            requiredLibraryRoots
        );
        LibraryMutationStamp combinedStamp = LibraryMutationStamp.Create(combinedRoots, merged!);
        if (!combinedStamp.Covers(combinedRoots))
        {
            return Incomplete(UncoveredSnapshotRootReason);
        }

        // The composite serves the validated children directly instead of rebuilding and
        // re-resolving every entry: zero path resolutions and zero entry-index building here,
        // Entries materialize lazily as the deduplicated first-then-second union, and every
        // evaluation/lookup walks the children's candidate entries in order. The composite carries
        // the combined stamp and the union of both inputs' roots, and no library metadata, so the
        // delta helpers refuse exactly like the rebuilt combined index did.
        return new OriginalArchiveIndex([first, second], combinedStamp);
    }

    /// <summary>
    /// Returns <paramref name="reloaded" /> after a caller reloaded the library graph, provided the
    /// reloaded index is non-null. A convenience for callers that replace a stale index.
    /// </summary>
    public OriginalArchiveIndex ReloadedFrom(OriginalArchiveIndex reloaded)
    {
        ArgumentNullException.ThrowIfNull(reloaded);
        return reloaded;
    }

    /// <summary>Runs a loader to reload a fresh index, cancelling with the caller's token.</summary>
    public async Task<OriginalArchiveIndex> ReloadAsync(
        Func<CancellationToken, Task<OriginalArchiveIndex>> load,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(load);
        OriginalArchiveIndex reloaded = await load(cancellationToken);
        return ReloadedFrom(reloaded);
    }

    /// <summary>
    /// Decides whether a mutation may target <paramref name="candidatePath" />.
    /// </summary>
    /// <param name="candidatePath">Path about to be mutated.</param>
    /// <param name="ownerChapterId">Chapter that owns the operation (used when the op targets its own original).</param>
    /// <param name="operationTargetsOwnOriginal">
    /// True only for an operation that is allowed to mutate the owner chapter's original archive:
    /// the candidate must be <see cref="PathIdentity.Same" /> as at least one entry owned by
    /// <paramref name="ownerChapterId" />, every other chapter's entry must be
    /// <see cref="PathIdentity.Different" />, and every same-chapter entry must be Same or
    /// Different (PossibleAlias/Unknown refuse). False for upscaled/auxiliary/destructive
    /// operations: the candidate must be <see cref="PathIdentity.Different" /> from every entry
    /// (any Same, PossibleAlias or Unknown refuses).
    /// </param>
    public ArchiveDecision Evaluate(
        string candidatePath,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        ILogger logger
    )
    {
        ArgumentNullException.ThrowIfNull(logger);

        ArchiveDecision? notCurrent = RefuseIfNotCurrentForMutation(
            candidatePath,
            ownerChapterId,
            logger
        );
        if (notCurrent is ArchiveDecision notCurrentRefusal)
        {
            return notCurrentRefusal;
        }

        ArchiveDecision? invalidCandidate = ValidateCandidatePath(
            candidatePath,
            ownerChapterId,
            logger,
            out string normalizedCandidate,
            out string resolvedCandidate
        );
        if (invalidCandidate is ArchiveDecision invalidDecision)
        {
            return invalidDecision;
        }

        if (operationTargetsOwnOriginal)
        {
            bool matchedOwn = false;
            foreach (
                IndexedEntry indexed in EnumerateOrderedCandidateEntries(
                    normalizedCandidate,
                    resolvedCandidate
                )
            )
            {
                Interlocked.Increment(ref _evaluationEntriesExamined);
                OriginalArchiveEntry entry = indexed.Entry;
                PathIdentity identity = ClassifyCandidateAgainstEntry(
                    indexed,
                    candidatePath,
                    normalizedCandidate,
                    resolvedCandidate
                );
                if (entry.ChapterId == ownerChapterId)
                {
                    if (identity == PathIdentity.Same)
                    {
                        matchedOwn = true;
                        continue;
                    }

                    if (identity == PathIdentity.Different)
                    {
                        continue;
                    }

                    string ownReason =
                        $"candidate '{candidatePath}' could not be proven identical to or distinct from the owner chapter {ownerChapterId}'s original archive entry '{entry.Path}' ({identity})";
                    logger.LogWarning(
                        "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                        ownerChapterId,
                        ownReason
                    );
                    return new ArchiveDecision(ArchiveMutationDecision.Refuse, ownReason);
                }

                if (identity != PathIdentity.Different)
                {
                    string conflictReason =
                        $"candidate '{candidatePath}' {DescribeConflict(identity)} original archive path '{entry.Path}' owned by chapter {entry.ChapterId}";
                    logger.LogWarning(
                        "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                        ownerChapterId,
                        conflictReason
                    );
                    return new ArchiveDecision(ArchiveMutationDecision.Refuse, conflictReason);
                }
            }

            if (!matchedOwn)
            {
                string noOwnReason =
                    $"candidate '{candidatePath}' does not match any original archive path owned by chapter {ownerChapterId}";
                logger.LogWarning(
                    "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                    ownerChapterId,
                    noOwnReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, noOwnReason);
            }

            ArchiveDecision? staleOwnDecision = RefuseIfStaleBeforeProceed(
                candidatePath,
                ownerChapterId,
                logger
            );
            if (staleOwnDecision is ArchiveDecision staleOwnRefusal)
            {
                return staleOwnRefusal;
            }

            return new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                $"candidate '{candidatePath}' is the original archive owned by chapter {ownerChapterId} and is distinct from every other recorded original archive path"
            );
        }

        foreach (
            IndexedEntry indexed in EnumerateOrderedCandidateEntries(
                normalizedCandidate,
                resolvedCandidate
            )
        )
        {
            Interlocked.Increment(ref _evaluationEntriesExamined);
            PathIdentity identity = ClassifyCandidateAgainstEntry(
                indexed,
                candidatePath,
                normalizedCandidate,
                resolvedCandidate
            );
            if (identity == PathIdentity.Different)
            {
                continue;
            }

            OriginalArchiveEntry entry = indexed.Entry;
            string conflictReason =
                $"candidate '{candidatePath}' {DescribeConflict(identity)} original archive path '{entry.Path}' owned by chapter {entry.ChapterId}; this operation does not target the owner's original archive";
            logger.LogWarning(
                "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                ownerChapterId,
                conflictReason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, conflictReason);
        }

        ArchiveDecision? staleDistinctDecision = RefuseIfStaleBeforeProceed(
            candidatePath,
            ownerChapterId,
            logger
        );
        if (staleDistinctDecision is ArchiveDecision staleDistinctRefusal)
        {
            return staleDistinctRefusal;
        }

        return new ArchiveDecision(
            ArchiveMutationDecision.Proceed,
            $"candidate '{candidatePath}' is proven distinct from all {ReportedEntryCount} recorded original archive paths"
        );
    }

    /// <summary>
    /// Decides whether an owned-original move may place chapter <paramref name="ownerChapterId" />'s
    /// original archive at <paramref name="candidatePath" />.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="Evaluate(string, int, bool, ILogger)" /> with
    /// <c>operationTargetsOwnOriginal: false</c>, this allows a candidate that is proven
    /// <see cref="PathIdentity.Same" /> as an entry owned by <paramref name="ownerChapterId" />
    /// (for example the chapter's own canonical title path when renaming to an existing alternative
    /// title), while still requiring the candidate to be <see cref="PathIdentity.Different" /> from
    /// every entry owned by another chapter and, when <paramref name="sourcePath" /> is supplied,
    /// from the move source. A candidate matching no entry (a new canonical title path) is allowed
    /// when proven distinct from every entry. Any <see cref="PathIdentity.PossibleAlias" /> or
    /// <see cref="PathIdentity.Unknown" /> relationship to any entry, a conflict with another
    /// chapter's entry, an invalid path, or a stale/incomplete index refuses.
    /// </remarks>
    public ArchiveDecision EvaluateOwnedMoveTarget(
        string candidatePath,
        int ownerChapterId,
        ILogger logger,
        string? sourcePath = null
    )
    {
        ArgumentNullException.ThrowIfNull(logger);

        ArchiveDecision? notCurrent = RefuseIfNotCurrentForMutation(
            candidatePath,
            ownerChapterId,
            logger
        );
        if (notCurrent is ArchiveDecision notCurrentRefusal)
        {
            return notCurrentRefusal;
        }

        ArchiveDecision? invalidCandidate = ValidateCandidatePath(
            candidatePath,
            ownerChapterId,
            logger,
            out string normalizedCandidate,
            out string resolvedCandidate
        );
        if (invalidCandidate is ArchiveDecision invalidDecision)
        {
            return invalidDecision;
        }

        if (sourcePath is not null)
        {
            PathIdentity sourceIdentity = ClassifyPathIdentity(candidatePath, sourcePath);
            if (sourceIdentity != PathIdentity.Different)
            {
                string sourceReason =
                    $"the move target '{candidatePath}' could not be proven distinct from the move source '{sourcePath}' ({sourceIdentity})";
                logger.LogWarning(
                    "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                    ownerChapterId,
                    sourceReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, sourceReason);
            }
        }

        bool matchedOwn = false;
        foreach (
            IndexedEntry indexed in EnumerateOrderedCandidateEntries(
                normalizedCandidate,
                resolvedCandidate
            )
        )
        {
            Interlocked.Increment(ref _evaluationEntriesExamined);
            PathIdentity identity = ClassifyCandidateAgainstEntry(
                indexed,
                candidatePath,
                normalizedCandidate,
                resolvedCandidate
            );
            OriginalArchiveEntry entry = indexed.Entry;
            if (entry.ChapterId == ownerChapterId)
            {
                if (identity == PathIdentity.Same)
                {
                    matchedOwn = true;
                    continue;
                }

                if (identity == PathIdentity.Different)
                {
                    continue;
                }

                string ownReason =
                    $"the move target '{candidatePath}' could not be proven identical to or distinct from the owner chapter {ownerChapterId}'s original archive entry '{entry.Path}' ({identity})";
                logger.LogWarning(
                    "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                    ownerChapterId,
                    ownReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, ownReason);
            }

            if (identity != PathIdentity.Different)
            {
                string conflictReason =
                    $"the move target '{candidatePath}' {DescribeConflict(identity)} original archive path '{entry.Path}' owned by chapter {entry.ChapterId}";
                logger.LogWarning(
                    "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                    ownerChapterId,
                    conflictReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, conflictReason);
            }
        }

        if (matchedOwn)
        {
            ArchiveDecision? staleMatchedOwnDecision = RefuseIfStaleBeforeProceed(
                candidatePath,
                ownerChapterId,
                logger
            );
            if (staleMatchedOwnDecision is ArchiveDecision staleMatchedOwnRefusal)
            {
                return staleMatchedOwnRefusal;
            }

            return new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                $"the move target '{candidatePath}' matches an original archive path owned by chapter {ownerChapterId} and is proven distinct from every other chapter's original archive path and from the move source"
            );
        }

        ArchiveDecision? staleNewTargetDecision = RefuseIfStaleBeforeProceed(
            candidatePath,
            ownerChapterId,
            logger
        );
        if (staleNewTargetDecision is ArchiveDecision staleNewTargetRefusal)
        {
            return staleNewTargetRefusal;
        }

        return new ArchiveDecision(
            ArchiveMutationDecision.Proceed,
            $"the move target '{candidatePath}' is proven distinct from all {ReportedEntryCount} recorded original archive paths and from the move source"
        );
    }

    /// <summary>
    /// Finds the earliest indexed original archive path owned by a chapter other than
    /// <paramref name="excludedChapterId" /> that is the same as or a possible alias of
    /// <paramref name="candidatePath" /> (identity Same, PossibleAlias or Unknown), mirroring the
    /// legacy sequential <c>IsSameOrAliasPath</c> check. Empty candidate/entry paths never match;
    /// whitespace paths classify as Unknown and therefore match.
    /// </summary>
    internal OriginalAliasResult FindSameOrAliasPath(string? candidatePath, int? excludedChapterId)
    {
        OriginalAliasResult? notCurrent = UnverifiableIfNotCurrent();
        if (notCurrent is not null)
        {
            return notCurrent;
        }

        if (string.IsNullOrEmpty(candidatePath))
        {
            return new OriginalAliasResult(OriginalAliasStatus.NoMatch);
        }

        string normalizedCandidatePath = string.Empty;
        string resolvedCandidatePath = string.Empty;
        bool normalizedCandidate = PhysicalPathResolver.TryNormalizeFullPath(
            candidatePath,
            out normalizedCandidatePath
        );
        bool resolvedCandidate =
            normalizedCandidate
            && PhysicalPathResolver.TryResolvePhysicalPath(
                candidatePath,
                out resolvedCandidatePath
            );

        OriginalAliasResult? match = null;
        if (!normalizedCandidate || !resolvedCandidate)
        {
            // An invalid/whitespace/unresolvable candidate cannot be proven Different from any
            // non-empty path (invalid/whitespace paths classify Unknown; same-normalized paths
            // classify Same), so the earliest eligible non-empty entry matches.
            foreach (OriginalArchiveEntry entry in Entries)
            {
                Interlocked.Increment(ref _evaluationEntriesExamined);
                if (excludedChapterId is int excluded && entry.ChapterId == excluded)
                {
                    continue;
                }

                if (string.IsNullOrEmpty(entry.Path))
                {
                    continue;
                }

                match = new OriginalAliasResult(OriginalAliasStatus.Match, entry);
                break;
            }
        }
        else
        {
            foreach (
                IndexedEntry indexed in EnumerateOrderedCandidateEntries(
                    normalizedCandidatePath,
                    resolvedCandidatePath
                )
            )
            {
                Interlocked.Increment(ref _evaluationEntriesExamined);
                OriginalArchiveEntry entry = indexed.Entry;
                if (excludedChapterId is int excluded && entry.ChapterId == excluded)
                {
                    continue;
                }

                if (string.IsNullOrEmpty(entry.Path))
                {
                    continue;
                }

                PathIdentity identity = ClassifyCandidateAgainstEntry(
                    indexed,
                    candidatePath,
                    normalizedCandidatePath,
                    resolvedCandidatePath
                );
                if (identity != PathIdentity.Different)
                {
                    match = new OriginalAliasResult(OriginalAliasStatus.Match, entry);
                    break;
                }
            }
        }

        if (match is not null)
        {
            return match;
        }

        OriginalAliasResult? staleAfterScan = UnverifiableIfNotCurrent();
        if (staleAfterScan is not null)
        {
            return staleAfterScan;
        }

        return new OriginalAliasResult(OriginalAliasStatus.NoMatch);
    }

    private OriginalAliasResult? UnverifiableIfNotCurrent()
    {
        string? reason = GetMutationStaleReason();
        return reason is null
            ? null
            : new OriginalAliasResult(OriginalAliasStatus.Unverifiable, UnverifiableReason: reason);
    }

    /// <summary>
    /// Returns the titles recorded for <paramref name="mangaId" /> in this index (primary title plus
    /// alternative/other titles, including stored alternatives), or null when the index does not
    /// carry title metadata or does not know that manga.
    /// </summary>
    internal IReadOnlyList<string>? GetTitlesForManga(int mangaId)
    {
        if (
            _titlesByMangaId is null
            || !_titlesByMangaId.TryGetValue(mangaId, out IReadOnlyList<string>? titles)
        )
        {
            return null;
        }

        return titles;
    }

    /// <summary>
    /// Builds the deterministic entry paths for a chapter from this index's stored root and titles:
    /// the row path first (when non-empty), then canonical title paths in title order, deduplicated
    /// per chapter. Returns false when the index does not carry library root/title metadata or does
    /// not know <paramref name="mangaId" />.
    /// </summary>
    internal bool TryBuildChapterEntryPaths(
        int mangaId,
        string? relativePath,
        string? fileName,
        out IReadOnlyList<string> paths
    )
    {
        paths = Array.Empty<string>();
        if (GetMutationStaleReason() is not null || _notRoot is null || _titlesByMangaId is null)
        {
            return false;
        }

        if (!_titlesByMangaId.TryGetValue(mangaId, out IReadOnlyList<string>? titles))
        {
            return false;
        }

        paths = BuildChapterEntryPaths(_notRoot, relativePath, fileName, titles);
        return true;
    }

    /// <summary>
    /// Returns a new complete, non-stale snapshot replacing every entry owned by
    /// <paramref name="chapterId" /> with entries for <paramref name="newPaths" />, inserting them
    /// at the first removed entry's position (or appending when the chapter had no entries).
    /// Returns null when the current index is stale/incomplete/unverifiable or lacks library
    /// metadata, or when any new path cannot be normalized and physically resolved. Unchanged
    /// entries reuse their already-resolved paths without touching the filesystem.
    /// </summary>
    internal OriginalArchiveIndex? TryReplaceChapterEntries(
        int chapterId,
        IReadOnlyList<string> newPaths
    )
    {
        if (
            GetMutationStaleReason() is not null
            || _notRoot is null
            || _titlesByMangaId is null
            || newPaths is null
        )
        {
            return null;
        }

        _entriesByChapter.TryGetValue(chapterId, out EntryBucket oldChapterBucket);
        bool hasOldChapterEntries = !oldChapterBucket.IsEmpty;
        int oldChapterEntryCount = oldChapterBucket.Count;
        long newOrderBucket = hasOldChapterEntries
            ? oldChapterBucket.FirstEntry!.Order.Bucket
            : _maxOrderBucket + 1;
        long maxOrderBucket = _maxOrderBucket;
        if (hasOldChapterEntries && newPaths.Count > 0)
        {
            maxOrderBucket = Math.Max(maxOrderBucket, newOrderBucket);
        }
        else if (!hasOldChapterEntries && newPaths.Count > 0)
        {
            maxOrderBucket = newOrderBucket;
        }

        Dictionary<string, IndexedEntry> reusableEntries = CollectReusableChapterEntries(
            oldChapterBucket
        );
        var newEntries = new List<IndexedEntry>(newPaths.Count);
        long resolvedEntryPathCalls = 0;
        // Fresh resolution context per delta call: the newly changed paths share memoized directory
        // prefixes with each other, while unchanged entries keep reusing resolved data and never
        // reach the filesystem.
        var resolutionContext = new PathResolutionContext();
        for (int newIndex = 0; newIndex < newPaths.Count; newIndex++)
        {
            var order = new OrderKey(newOrderBucket, newIndex);
            var newEntry = new OriginalArchiveEntry(chapterId, newPaths[newIndex]);
            IndexedEntry indexed;
            if (
                PhysicalPathResolver.TryNormalizeFullPath(
                    newPaths[newIndex],
                    out string normalizedNewPath
                ) && reusableEntries.TryGetValue(normalizedNewPath, out IndexedEntry? reusable)
            )
            {
                // Reusing normalized/resolved data avoids touching the filesystem for paths that
                // did not change in this delta; only the order and owning entry path are rebuilt.
                indexed = new IndexedEntry(
                    order,
                    newEntry,
                    reusable.NormalizedPath,
                    reusable.ResolvedPath
                );
            }
            else
            {
                resolvedEntryPathCalls++;
                indexed = ResolveEntry(newEntry, order, resolutionContext);
            }

            if (!indexed.IsHealthy)
            {
                return null;
            }

            newEntries.Add(indexed);
        }

        ImmutableDictionary<string, EntryBucket> byNormalized = _entriesByNormalizedPath;
        ImmutableDictionary<string, EntryBucket> byResolved = _entriesByResolvedPath;
        ImmutableDictionary<string, EntryBucket> byResolvedIgnoreCase =
            _entriesByResolvedPathIgnoreCase;
        ImmutableDictionary<int, EntryBucket> byChapter = _entriesByChapter;
        ImmutableSortedSet<IndexedEntry> fallbackEntries = _fallbackEntries;
        long entryOperations = 0;

        if (hasOldChapterEntries)
        {
            foreach (IndexedEntry oldEntry in oldChapterBucket.Enumerate())
            {
                if (oldEntry.ResolvedPath is string oldResolvedPath)
                {
                    byNormalized = RemoveBucketEntry(
                        byNormalized,
                        oldEntry.NormalizedPath!,
                        oldEntry
                    );
                    byResolved = RemoveBucketEntry(byResolved, oldResolvedPath, oldEntry);
                    byResolvedIgnoreCase = RemoveBucketEntry(
                        byResolvedIgnoreCase,
                        oldResolvedPath,
                        oldEntry
                    );
                }
                else
                {
                    fallbackEntries = fallbackEntries.Remove(oldEntry);
                }

                entryOperations++;
            }

            byChapter = byChapter.Remove(chapterId);
        }

        if (newEntries.Count > 0)
        {
            EntryBucket chapterEntries = EntryBucket.Empty;
            foreach (IndexedEntry newEntry in newEntries)
            {
                byNormalized = AddBucketEntry(byNormalized, newEntry.NormalizedPath!, newEntry);
                byResolved = AddBucketEntry(byResolved, newEntry.ResolvedPath!, newEntry);
                byResolvedIgnoreCase = AddBucketEntry(
                    byResolvedIgnoreCase,
                    newEntry.ResolvedPath!,
                    newEntry
                );
                chapterEntries = chapterEntries.Add(newEntry);
                entryOperations++;
            }

            byChapter = byChapter.SetItem(chapterId, chapterEntries);
        }

        return new OriginalArchiveIndex(
            new IndexedState(
                byNormalized,
                byResolved,
                byResolvedIgnoreCase,
                byChapter,
                fallbackEntries,
                EntryCount: _entryCount - oldChapterEntryCount + newEntries.Count,
                MaxOrderBucket: maxOrderBucket,
                NotRoot: _notRoot,
                TitlesByMangaId: _titlesByMangaId,
                IsComplete: true,
                FailureReason: null,
                ResolvedEntryPathCallCount: resolvedEntryPathCalls,
                EntryOperationsCount: entryOperations
            ),
            _stamp
        );
    }

    private static Dictionary<string, IndexedEntry> CollectReusableChapterEntries(
        EntryBucket chapterBucket
    )
    {
        var reusable = new Dictionary<string, IndexedEntry>(StringComparer.Ordinal);
        if (chapterBucket.IsEmpty)
        {
            return reusable;
        }

        foreach (IndexedEntry oldEntry in chapterBucket.Enumerate())
        {
            if (oldEntry.NormalizedPath is string normalized && oldEntry.ResolvedPath is not null)
            {
                // Keep the first occurrence so a duplicate old path reuses one resolved spelling.
                reusable.TryAdd(normalized, oldEntry);
            }
        }

        return reusable;
    }

    /// <summary>
    ///     Returns a new complete, non-stale snapshot with <paramref name="chapterId" />'s entry
    ///     matching <paramref name="sourcePath" /> replaced by <paramref name="targetPath" /> and
    ///     the chapter's other entries kept. Paths are compared by normalized full path when both
    ///     normalize, falling back to an ordinal exact match; resolved paths are deliberately not
    ///     compared. Duplicate paths are collapsed to their first occurrence. Returns null when the
    ///     index is stale/incomplete/unverifiable, the chapter has no matching entry, or
    ///     <see cref="TryReplaceChapterEntries" /> rejects the resulting paths (for example an
    ///     invalid target or missing library metadata).
    /// </summary>
    internal OriginalArchiveIndex? TryMoveChapterPath(
        int chapterId,
        string sourcePath,
        string targetPath
    )
    {
        if (
            GetMutationStaleReason() is not null
            || _notRoot is null
            || _titlesByMangaId is null
            || !_entriesByChapter.TryGetValue(chapterId, out EntryBucket chapterBucket)
            || chapterBucket.IsEmpty
        )
        {
            return null;
        }

        bool matched = false;
        var paths = new List<string>(chapterBucket.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (IndexedEntry oldEntry in chapterBucket.Enumerate())
        {
            if (PathsMatch(oldEntry.Entry.Path, sourcePath))
            {
                matched = true;
                AddDedupedPath(paths, seen, targetPath);
            }
            else
            {
                AddDedupedPath(paths, seen, oldEntry.Entry.Path);
            }
        }

        if (!matched)
        {
            return null;
        }

        return TryReplaceChapterEntries(chapterId, paths);
    }

    /// <summary>
    ///     Returns a new complete, non-stale snapshot with every entry of
    ///     <paramref name="chapterId" /> matching <paramref name="path" /> removed and the chapter's
    ///     other entries kept. Matching compares normalized full paths when possible and falls back
    ///     to an ordinal exact match. Returns null when the index is stale/incomplete/unverifiable or
    ///     the chapter has no matching entry.
    /// </summary>
    internal OriginalArchiveIndex? TryRemoveChapterPath(int chapterId, string path)
    {
        if (
            GetMutationStaleReason() is not null
            || _notRoot is null
            || _titlesByMangaId is null
            || !_entriesByChapter.TryGetValue(chapterId, out EntryBucket chapterBucket)
            || chapterBucket.IsEmpty
        )
        {
            return null;
        }

        bool matched = false;
        var paths = new List<string>(chapterBucket.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (IndexedEntry oldEntry in chapterBucket.Enumerate())
        {
            if (PathsMatch(oldEntry.Entry.Path, path))
            {
                matched = true;
                continue;
            }

            AddDedupedPath(paths, seen, oldEntry.Entry.Path);
        }

        if (!matched)
        {
            return null;
        }

        return TryReplaceChapterEntries(chapterId, paths);
    }

    /// <summary>
    ///     Returns true when this snapshot may answer a chapter entry mutation query (complete,
    ///     not stale, and backed by library metadata, mirroring the precondition of
    ///     <see cref="TryRemoveChapterPath" /> and <see cref="TryMoveChapterPath" />). A usable
    ///     snapshot may still legitimately have no entry for a queried chapter/path; an unusable
    ///     one must be treated as unable to answer rather than as absent.
    /// </summary>
    internal bool IsChapterPathLookupUsable =>
        GetMutationStaleReason() is null && _notRoot is not null && _titlesByMangaId is not null;

    /// <summary>
    ///     Returns true when this snapshot may answer a chapter entry mutation query (complete,
    ///     not stale, and backed by library metadata, mirroring the precondition of
    ///     <see cref="TryRemoveChapterPath" /> and <see cref="TryMoveChapterPath" />) and
    ///     <paramref name="chapterId" /> has an entry matching <paramref name="path" /> by
    ///     normalized full path (falling back to an ordinal exact match). Inspects only the
    ///     chapter's bucket and never materializes <see cref="Entries" />.
    /// </summary>
    internal bool HasChapterPath(int chapterId, string path)
    {
        if (
            !IsChapterPathLookupUsable
            || !_entriesByChapter.TryGetValue(chapterId, out EntryBucket chapterBucket)
            || chapterBucket.IsEmpty
        )
        {
            return false;
        }

        foreach (IndexedEntry entry in chapterBucket.Enumerate())
        {
            if (PathsMatch(entry.Entry.Path, path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Returns a new complete, non-stale snapshot adding <paramref name="paths" /> to
    ///     <paramref name="chapterId" />'s existing entries (deduplicated by normalized path when
    ///     possible, else exact path); when the chapter has no entries the new paths are appended at
    ///     the end. Unchanged entries reuse their resolved data. The chapter id is owned by the
    ///     caller and no synthetic entry is invented: id 0 is neither special-cased nor rejected, and
    ///     callers should pass the chapter's real id. Returns null on stale/incomplete/unverifiable
    ///     metadata, a null path list, or a path <see cref="TryReplaceChapterEntries" /> rejects.
    /// </summary>
    internal OriginalArchiveIndex? TryAddChapterPaths(int chapterId, IReadOnlyList<string> paths)
    {
        if (
            GetMutationStaleReason() is not null
            || _notRoot is null
            || _titlesByMangaId is null
            || paths is null
        )
        {
            return null;
        }

        var combined = new List<string>(paths.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (_entriesByChapter.TryGetValue(chapterId, out EntryBucket chapterBucket))
        {
            foreach (IndexedEntry oldEntry in chapterBucket.Enumerate())
            {
                AddDedupedPath(combined, seen, oldEntry.Entry.Path);
            }
        }

        foreach (string path in paths)
        {
            AddDedupedPath(combined, seen, path);
        }

        return TryReplaceChapterEntries(chapterId, combined);
    }

    private static bool PathsMatch(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (
            PhysicalPathResolver.TryNormalizeFullPath(left, out string normalizedLeft)
            && PhysicalPathResolver.TryNormalizeFullPath(right, out string normalizedRight)
        )
        {
            return string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
        }

        return string.Equals(left, right, StringComparison.Ordinal);
    }

    private static void AddDedupedPath(List<string> paths, HashSet<string> seen, string? path)
    {
        string key = PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized)
            ? "N:" + normalized
            : "R:" + (path ?? string.Empty);
        if (seen.Add(key))
        {
            paths.Add(path!);
        }
    }

    private ArchiveDecision? RefuseIfStaleBeforeProceed(
        string candidatePath,
        int ownerChapterId,
        ILogger logger
    )
    {
        BeforeProceedCheck?.Invoke(this);
        return RefuseIfNotCurrentForMutation(candidatePath, ownerChapterId, logger);
    }

    private ArchiveDecision? RefuseIfNotCurrentForMutation(
        string candidatePath,
        int ownerChapterId,
        ILogger logger
    )
    {
        string? reason = GetMutationStaleReason();
        if (reason is null)
        {
            return null;
        }

        logger.LogWarning(
            "Refusing archive operation for chapter {OwnerChapterId} on candidate {CandidatePath}: {Reason}. Reload the index before mutating.",
            ownerChapterId,
            candidatePath,
            reason
        );
        return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
    }

    private ArchiveDecision? ValidateCandidatePath(
        string candidatePath,
        int ownerChapterId,
        ILogger logger,
        out string normalizedCandidate,
        out string resolvedCandidate
    )
    {
        normalizedCandidate = string.Empty;
        resolvedCandidate = string.Empty;

        if (
            string.IsNullOrWhiteSpace(candidatePath)
            || !PhysicalPathResolver.TryNormalizeFullPath(candidatePath, out normalizedCandidate)
        )
        {
            normalizedCandidate = string.Empty;
            string reason = $"the candidate path '{candidatePath}' is empty or invalid";
            logger.LogWarning(
                "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                ownerChapterId,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (IsStale)
        {
            string reason =
                "the original archive index is stale because the library changed after it was loaded";
            logger.LogWarning(
                "Refusing archive operation for chapter {OwnerChapterId} on candidate {CandidatePath}: {Reason}. Reload the index before mutating.",
                ownerChapterId,
                candidatePath,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (!IsComplete)
        {
            string reason =
                $"the original archive index is incomplete ({FailureReason ?? "unknown load failure"})";
            logger.LogWarning(
                "Refusing archive operation for chapter {OwnerChapterId} on candidate {CandidatePath}: {Reason}. No file was changed.",
                ownerChapterId,
                candidatePath,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (!PhysicalPathResolver.TryResolvePhysicalPath(candidatePath, out resolvedCandidate))
        {
            resolvedCandidate = string.Empty;
            string reason =
                $"the candidate path '{candidatePath}' could not be resolved (broken or looping symlink or inaccessible component)";
            logger.LogWarning(
                "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                ownerChapterId,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        return null;
    }

    private PathIdentity ClassifyPathIdentity(string candidatePath, string entryPath)
    {
        Interlocked.Increment(ref _classifyPathIdentityCalls);
        return ArchiveFileSafety.ClassifyPathIdentity(candidatePath, entryPath);
    }

    private List<IndexedEntry> CollectHealthyCandidateEntries(
        string normalizedCandidate,
        string resolvedCandidate
    )
    {
        var candidates = new List<IndexedEntry>();
        AddBucketEntries(_entriesByNormalizedPath, normalizedCandidate, candidates);
        AddBucketEntries(_entriesByResolvedPath, resolvedCandidate, candidates);
        AddBucketEntries(_entriesByResolvedPathIgnoreCase, resolvedCandidate, candidates);
        if (candidates.Count <= 1)
        {
            return candidates;
        }

        candidates.Sort(static (left, right) => left.Order.CompareTo(right.Order));
        int writeIndex = 1;
        for (int readIndex = 1; readIndex < candidates.Count; readIndex++)
        {
            if (candidates[readIndex].Order.CompareTo(candidates[writeIndex - 1].Order) != 0)
            {
                candidates[writeIndex++] = candidates[readIndex];
            }
        }

        if (writeIndex < candidates.Count)
        {
            candidates.RemoveRange(writeIndex, candidates.Count - writeIndex);
        }

        return candidates;
    }

    private static void AddBucketEntries<TKey>(
        ImmutableDictionary<TKey, EntryBucket> buckets,
        TKey key,
        List<IndexedEntry> target
    )
        where TKey : notnull
    {
        if (buckets.TryGetValue(key, out EntryBucket bucket))
        {
            if (bucket.Single is IndexedEntry single)
            {
                target.Add(single);
            }
            else if (bucket.Multiple is not null)
            {
                target.AddRange(bucket.Multiple);
            }
        }
    }

    private IEnumerable<IndexedEntry> EnumerateOrderedCandidateEntries(
        string normalizedCandidate,
        string resolvedCandidate
    )
    {
        if (_compositeChildren is OriginalArchiveIndex[] children)
        {
            // Walk the children's candidate entries in order as if one index: each child merges its
            // own healthy candidates with its own fallback entries, and the first child's entries
            // come first — the same sequence the rebuilt combined index produced, without ever
            // building a merged index.
            foreach (OriginalArchiveIndex child in FlattenCompositeChildren(children))
            {
                foreach (
                    IndexedEntry indexed in child.EnumerateOrderedCandidateEntries(
                        normalizedCandidate,
                        resolvedCandidate
                    )
                )
                {
                    yield return indexed;
                }
            }

            yield break;
        }

        List<IndexedEntry> healthyCandidates = CollectHealthyCandidateEntries(
            normalizedCandidate,
            resolvedCandidate
        );
        int healthyIndex = 0;
        using var fallbackEnumerator = _fallbackEntries.GetEnumerator();
        bool hasFallback = fallbackEnumerator.MoveNext();
        while (healthyIndex < healthyCandidates.Count || hasFallback)
        {
            if (
                healthyIndex < healthyCandidates.Count
                && (
                    !hasFallback
                    || healthyCandidates[healthyIndex]
                        .Order.CompareTo(fallbackEnumerator.Current.Order) < 0
                )
            )
            {
                yield return healthyCandidates[healthyIndex++];
                continue;
            }

            IndexedEntry fallback = fallbackEnumerator.Current;
            hasFallback = fallbackEnumerator.MoveNext();
            yield return fallback;
        }
    }

    private PathIdentity ClassifyCandidateAgainstEntry(
        IndexedEntry indexed,
        string candidatePath,
        string normalizedCandidate,
        string resolvedCandidate
    )
    {
        if (indexed.ResolvedPath is string resolvedEntry)
        {
            if (
                string.Equals(indexed.NormalizedPath, normalizedCandidate, StringComparison.Ordinal)
                || string.Equals(resolvedEntry, resolvedCandidate, StringComparison.Ordinal)
            )
            {
                return PathIdentity.Same;
            }

            // Healthy entries outside the lexical/exact buckets only reach here for a
            // case-only collision in the ignore-case resolved bucket.
            return ClassifyPathIdentity(candidatePath, indexed.Entry.Path);
        }

        // Fallback entry: identity is derivable without filesystem classification. A
        // lexically-normalized path that could not be physically resolved is Same only on exact
        // normalized equality; every other fallback case is Unknown.
        if (
            indexed.NormalizedPath is string normalizedEntry
            && string.Equals(normalizedEntry, normalizedCandidate, StringComparison.Ordinal)
        )
        {
            return PathIdentity.Same;
        }

        return PathIdentity.Unknown;
    }

    private static string DescribeConflict(PathIdentity identity) =>
        identity switch
        {
            PathIdentity.Same => "is the same as",
            PathIdentity.PossibleAlias => "may be an alias of",
            _ => "could not be verified distinct from",
        };

    private static OriginalArchiveIndex Incomplete(string reason) =>
        new([], isComplete: false, failureReason: reason);

    private static void EnumerateMangaTitles(Manga manga, List<string> titles)
    {
        if (
            !string.IsNullOrEmpty(manga.PrimaryTitle)
            && !titles.Contains(manga.PrimaryTitle, StringComparer.Ordinal)
        )
        {
            titles.Add(manga.PrimaryTitle);
        }

        if (manga.OtherTitles is null)
        {
            return;
        }

        foreach (MangaAlternativeTitle alternative in manga.OtherTitles)
        {
            if (
                !string.IsNullOrEmpty(alternative.Title)
                && !titles.Contains(alternative.Title, StringComparer.Ordinal)
            )
            {
                titles.Add(alternative.Title);
            }
        }
    }

    private static List<OriginalArchiveEntry> BuildEntries(
        string notRoot,
        IReadOnlyDictionary<int, IReadOnlyList<string>> titlesByMangaId,
        IReadOnlyList<ChapterRow> chapterRows
    )
    {
        var entries = new List<OriginalArchiveEntry>();
        foreach (ChapterRow row in chapterRows)
        {
            IReadOnlyList<string>? rowTitles =
                !string.IsNullOrEmpty(row.FileName)
                && titlesByMangaId.TryGetValue(row.MangaId, out IReadOnlyList<string>? foundTitles)
                    ? foundTitles
                    : null;
            foreach (
                string path in BuildChapterEntryPaths(
                    notRoot,
                    row.RelativePath,
                    row.FileName,
                    rowTitles
                )
            )
            {
                entries.Add(new OriginalArchiveEntry(row.Id, path));
            }
        }

        return entries;
    }

    private static IReadOnlyList<string> BuildChapterEntryPaths(
        string notRoot,
        string? relativePath,
        string? fileName,
        IReadOnlyList<string>? titles
    )
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(relativePath))
        {
            try
            {
                string rowPath = Path.Combine(notRoot, relativePath);
                if (seen.Add(rowPath))
                {
                    paths.Add(rowPath);
                }
            }
            catch
            {
                // An invalid stored path cannot identify a real archive.
            }
        }

        if (!string.IsNullOrEmpty(fileName) && titles is not null)
        {
            foreach (string title in titles)
            {
                try
                {
                    string canonical = Path.Combine(
                        notRoot,
                        ChapterArchivePath.Relative(title, fileName)
                    );
                    if (seen.Add(canonical))
                    {
                        paths.Add(canonical);
                    }
                }
                catch
                {
                    // An unconstructable canonical path cannot identify a real archive.
                }
            }
        }

        return paths;
    }

    private sealed record ChapterRow(int Id, int MangaId, string? RelativePath, string? FileName);

    private readonly record struct OrderKey(long Bucket, int Position) : IComparable<OrderKey>
    {
        public int CompareTo(OrderKey other)
        {
            int bucketComparison = Bucket.CompareTo(other.Bucket);
            return bucketComparison != 0 ? bucketComparison : Position.CompareTo(other.Position);
        }
    }

    private sealed record IndexedEntry(
        OrderKey Order,
        OriginalArchiveEntry Entry,
        string? NormalizedPath,
        string? ResolvedPath
    ) : IComparable<IndexedEntry>
    {
        public bool IsHealthy => ResolvedPath is not null;

        public int CompareTo(IndexedEntry? other) =>
            other is null ? 1 : Order.CompareTo(other.Order);
    }

    /// <summary>
    /// Compact immutable bucket: a unique path/chapter holds a single inline entry without a tree
    /// allocation, growing to a sorted set only when several entries share the key and collapsing
    /// back to the inline form when removals leave one entry.
    /// </summary>
    private readonly record struct EntryBucket(
        IndexedEntry? Single,
        ImmutableSortedSet<IndexedEntry>? Multiple
    )
    {
        public static EntryBucket Empty => default;

        public bool IsEmpty => Single is null && Multiple is null;

        public int Count => Single is not null ? 1 : Multiple?.Count ?? 0;

        public IndexedEntry? FirstEntry => Single ?? Multiple?.FirstOrDefault();

        public EntryBucket Add(IndexedEntry entry)
        {
            if (Single is IndexedEntry single)
            {
                return new EntryBucket(
                    Single: null,
                    Multiple: ImmutableSortedSet<IndexedEntry>.Empty.Add(single).Add(entry)
                );
            }

            if (Multiple is not null)
            {
                return new EntryBucket(null, Multiple.Add(entry));
            }

            return new EntryBucket(entry, null);
        }

        public EntryBucket Remove(IndexedEntry entry)
        {
            if (Single is IndexedEntry single)
            {
                return single.Order.CompareTo(entry.Order) == 0 ? Empty : this;
            }

            if (Multiple is null)
            {
                return this;
            }

            ImmutableSortedSet<IndexedEntry> remaining = Multiple.Remove(entry);
            if (remaining.IsEmpty)
            {
                return Empty;
            }

            return remaining.Count == 1
                ? new EntryBucket(remaining.First(), null)
                : new EntryBucket(null, remaining);
        }

        public IEnumerable<IndexedEntry> Enumerate()
        {
            if (Single is IndexedEntry single)
            {
                yield return single;
                yield break;
            }

            if (Multiple is not null)
            {
                foreach (IndexedEntry entry in Multiple)
                {
                    yield return entry;
                }
            }
        }
    }

    private sealed record IndexedState(
        ImmutableDictionary<string, EntryBucket> EntriesByNormalizedPath,
        ImmutableDictionary<string, EntryBucket> EntriesByResolvedPath,
        ImmutableDictionary<string, EntryBucket> EntriesByResolvedPathIgnoreCase,
        ImmutableDictionary<int, EntryBucket> EntriesByChapter,
        ImmutableSortedSet<IndexedEntry> FallbackEntries,
        int EntryCount,
        long MaxOrderBucket,
        string? NotRoot,
        IReadOnlyDictionary<int, IReadOnlyList<string>>? TitlesByMangaId,
        bool IsComplete,
        string? FailureReason,
        long ResolvedEntryPathCallCount,
        long EntryOperationsCount
    );
}
