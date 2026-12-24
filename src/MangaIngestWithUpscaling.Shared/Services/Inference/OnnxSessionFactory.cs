using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using MangaIngestWithUpscaling.Shared.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.EP.WebGpu;

namespace MangaIngestWithUpscaling.Shared.Services.Inference;

[RegisterSingleton]
public sealed class OnnxSessionFactory(
    IOptions<UpscalerConfig> config,
    ILogger<OnnxSessionFactory> logger
) : IOnnxSessionFactory
{
    private static readonly Lock WebGpuInitLock = new();
    private static bool _webGpuRegistered;
    private static bool? _cudaAvailable;
    private static bool? _openVinoAvailable;
    private static bool? _migraphxAvailable;
    private static bool? _directMlAvailable;
    private readonly Lock _lock = new();

    /// <summary>
    /// Serializes the two synchronous cache-flush paths (<see cref="ReleaseCachedSessions"/> and
    /// <see cref="EvictIdleUpscaleSessions"/>) so a concurrent flush and eviction cannot interleave
    /// their cache snapshots and return before the other's batch has been disposed. Taken before
    /// <see cref="_lock"/> (never while holding it) and held across the whole operation, including
    /// the write lock; <see cref="Dispose"/> deliberately does not take it.
    /// </summary>
    private readonly Lock _synchronousDisposeGate = new();

    private readonly Lock _backendGate = new();
    private GpuBackend? _resolvedBackend;

    /// <summary>
    /// Set by a provider probe that failed without an absence verdict (see the CUDA probe's broad
    /// catch), and read by <see cref="GetEffectiveBackend"/> to decide whether the resolution it
    /// produced is final or merely what a not-yet-ready driver left. A resolution that skipped a
    /// higher-priority candidate for such a reason is provisional whether it landed on CPU or on a
    /// lower-priority accelerator. Both sides go through <see cref="_backendGate"/>:
    /// <see cref="GetEffectiveBackend"/> resets and reads it under the gate, and
    /// <see cref="MarkProbeTransient"/> sets it under the same gate, so a probe on a session-creation
    /// thread cannot land between that reset and read and make an unrelated resolution provisional.
    /// </summary>
    private bool _probeWasTransient;

    /// <summary>
    /// Records that a provider probe failed without an absence verdict, so the resolution it belongs
    /// to is retried rather than latched. Taken under <see cref="_backendGate"/> to serialize with
    /// <see cref="GetEffectiveBackend"/>'s reset-and-read window. The lock is reentrant, so the
    /// probes reached from a resolution that already holds it (via
    /// <see cref="ResolveEffectiveBackend"/>) can call this too.
    /// </summary>
    private void MarkProbeTransient()
    {
        lock (_backendGate)
        {
            _probeWasTransient = true;
        }
    }

    /// <summary>
    /// Whether the cached resolution was produced while some higher-priority provider was skipped for
    /// a transient reason (or the resolution itself failed transiently and fell back to CPU). Such a
    /// resolution is retried on <see cref="BackendTransientRetryInterval"/> rather than latched.
    /// </summary>
    private bool _backendResolutionWasTransient;

    private DateTime _lastBackendResolutionUtc = DateTime.MinValue;

    /// <summary>
    /// How long a resolution produced under a transient probe failure stays cached before the probe is
    /// retried. Long enough that a persistently failing provider does not re-probe on every call (the
    /// resolution is real work, and it once ran once per page), short enough that a driver that
    /// becomes ready after boot is picked up without a process restart.
    /// </summary>
    private static readonly TimeSpan BackendTransientRetryInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// One cache namespace. Entries are keyed by (model full path, variant) and ordered by
    /// least-recently-used; the dictionary and the list are only ever modified together under
    /// <see cref="_lock"/>, which is what lets an entry carry its list node for O(1) recency
    /// touches.
    /// </summary>
    private sealed class NamespaceCache
    {
        public Dictionary<SessionCacheKey, CacheEntry> Entries { get; } = new();
        public LinkedList<SessionCacheKey> Lru { get; } = new();
    }

    /// <summary>A cache entry's key: the model's full path plus the variant ("" for the default namespace).</summary>
    private readonly record struct SessionCacheKey(string ModelPath, string Variant);

    private sealed class CacheEntry
    {
        public required SessionCacheKey Key { get; init; }
        public required InferenceSession Session { get; init; }

        /// <summary>
        /// Active leases (see <see cref="AcquireSession"/>). An entry with leases is skipped by
        /// eviction even when the cache is over capacity: a session a caller is running on stays
        /// resident for the next page instead of being retired and rebuilt.
        /// </summary>
        public int Leases;

        public LinkedListNode<SessionCacheKey>? Node;
    }

    /// <summary>
    /// The default namespace: the detector's and the calibrator's sessions, keyed by model path
    /// with an empty variant. Capacity is <see cref="MaxCachedSessions"/> (one) whatever
    /// <see cref="UpscalerConfig.MaxCachedSessions"/> says — the upscaler's capacity buys the
    /// upscale namespace only, and the detector keeps the single-session behaviour it was measured
    /// with.
    /// </summary>
    private readonly NamespaceCache _defaultSessions = new();

    /// <summary>
    /// The upscale namespace: the upscaler's sessions, keyed by (model path, variant). Capacity
    /// comes from <see cref="GetEffectiveSessionCapacity"/>.
    /// </summary>
    private readonly NamespaceCache _upscaleSessions = new();

    /// <summary>
    /// One upcoming-use hint: the normalized key and its distance (lower is sooner), plus a
    /// generation that identifies this key's current hint entry. The generation survives an
    /// ordinary <see cref="SetUpscaleSessionHints"/> refresh of the same key so an in-flight
    /// preload for a still-upcoming key can finish, and changes when the key is removed and
    /// later re-added so a preload started for the older hint cannot insert.
    /// </summary>
    private readonly record struct UpscaleHint(int Distance, long Generation);

    /// <summary>
    /// Upcoming-use hints for the upscale namespace, keyed by the normalized cache key. Guarded by
    /// <see cref="_lock"/> along with <see cref="_orderedUpscaleHints"/>.
    /// </summary>
    private readonly Dictionary<SessionCacheKey, UpscaleHint> _upscaleHints = new();

    /// <summary>
    /// The hinted keys in ascending distance order (stable for ties). Guarded by
    /// <see cref="_lock"/>.
    /// </summary>
    private readonly List<SessionCacheKey> _orderedUpscaleHints = new();

    /// <summary>
    /// Bumped by <see cref="ClearUpscaleSessionHints"/>, cache invalidations/flushes, backend
    /// demotion, disposal and a change in the effective upscale capacity; a preload snapshots it
    /// and discards what it built if the epoch moved while the build was in flight. Ordinary hint
    /// refreshes do not bump it. Guarded by <see cref="_lock"/>.
    /// </summary>
    private long _hintEpoch;

    /// <summary>Source of <see cref="UpscaleHint.Generation"/> values. Guarded by <see cref="_lock"/>.</summary>
    private long _nextHintGeneration;

    /// <summary>
    /// Incremented on every hint replacement or clear so an in-flight preload can tell that the
    /// plan was refreshed while it was building. If the key is absent after such a refresh, the
    /// preload discards its result; an ordinary refresh that keeps the key does not. Guarded by
    /// <see cref="_lock"/>.
    /// </summary>
    private long _hintRefreshVersion;

    /// <summary>
    /// The effective upscale capacity last observed in a foreground acquire/release (or by a
    /// preload), or null before the first observation. A change clears hints and invalidates any
    /// preload built against the previous capacity without blocking foreground acquires.
    /// Guarded by <see cref="_lock"/>.
    /// </summary>
    private int? _lastObservedUpscaleCapacity;

    /// <summary>
    /// The cancellation source of the one preload currently in progress, if any. Guarded by
    /// <see cref="_lock"/>; cancelled from Clear/invalidation/capacity change/hint removal.
    /// </summary>
    private CancellationTokenSource? _preloadCts;
    private SessionCacheKey? _preloadKey;

    /// <summary>
    /// Set while a preload is running (compare-exchanged, reset in its finally) so only one
    /// preload builds at a time. Foreground acquires never inspect it and never wait on it.
    /// </summary>
    private int _preloadInProgress;

    /// <summary>
    /// Sessions removed from the cache (evicted or invalidated) that a caller may still be running
    /// under an inference scope. They are disposed by <see cref="DrainRetired"/>, which takes the
    /// write lock and therefore waits for every scope to drain, so a caller can never Run a session
    /// this factory has already freed.
    /// <para>
    /// Eviction cannot dispose inline: it happens while the evicting caller holds its own read scope
    /// (the fetch is taken inside the scope, see <see cref="AcquireSessionOrFetch"/> docs on call
    /// sites), and taking the write lock from inside a read scope would deadlock the same thread.
    /// </para>
    /// </summary>
    private readonly HashSet<InferenceSession> _retired = new(ReferenceEqualityComparer.Instance);
    private int _drainScheduled;

    private readonly ReaderWriterLockSlim _activeExecutionLock = new(
        LockRecursionPolicy.SupportsRecursion
    );

    /// <summary>
    /// The default namespace's capacity: one session, the behaviour the detector and the
    /// calibrator were measured with. The upscale namespace's capacity comes from
    /// <see cref="UpscalerConfig.MaxCachedSessions"/> and <see cref="GetEffectiveSessionCapacity"/>.
    /// </summary>
    public const int MaxCachedSessions = 1;

    /// <summary>
    /// The capacity automatic (<see cref="UpscalerConfig.MaxCachedSessions"/> = 0) resolves to on
    /// CUDA, the one backend whose per-shape buffer accumulation a multi-session cache pays for
    /// with measured rebuilds instead of GTT spills. Every other resolved backend keeps one
    /// session per model.
    /// </summary>
    internal const int AutoCudaSessionCacheCapacity = 3;

    /// <summary>
    /// Test seam: when set, it replaces the backend-to-capacity resolution so tests can exercise
    /// multi-session caching on a host without a CUDA device. Null in production.
    /// </summary>
    internal Func<Shared.Configuration.GpuBackend, int>? CapacityResolverOverride { get; set; }

    /// <summary>
    /// Test seam: when set, it replaces the backend resolution used by
    /// <see cref="TryPreloadUpscaleSession"/> so preload can be exercised on a host whose resolved
    /// backend is not CUDA. Null in production, where preload reads
    /// <see cref="GetEffectiveBackend"/> and requires CUDA.
    /// </summary>
    internal Func<Shared.Configuration.GpuBackend>? PreloadBackendOverride { get; set; }

    /// <summary>
    /// Test seam: when set, it replaces the <see cref="CreateSession"/> call in a preload so a
    /// test can block inside the build, inject a failure, or keep the returned session to verify
    /// that an invalidated preload disposes it. Null in production.
    /// </summary>
    internal Func<string, InferenceSession>? PreloadSessionCreatorOverride { get; set; }

    /// <summary>
    /// Test seam: invoked with the CUDA provider options <see cref="TryConfigureCuda"/> is about to
    /// apply, so a test can verify on a host without a CUDA device that the resolved options
    /// (device id, arena strategy, <c>prefer_nhwc</c>) actually travel through the provider
    /// configuration path rather than only through <see cref="BuildCudaProviderOptions"/>. Null in
    /// production.
    /// </summary>
    internal Action<IReadOnlyDictionary<string, string>>? CudaProviderOptionsForTests { get; set; }

    private volatile bool _disposed;

    public IDisposable EnterInferenceScope()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _activeExecutionLock.EnterReadLock();
        return new InferenceScopeDisposable(_activeExecutionLock);
    }

    private sealed class InferenceScopeDisposable(ReaderWriterLockSlim lockSlim) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                lockSlim.ExitReadLock();
            }
        }
    }

    public InferenceSession GetOrCreateSession(string modelPath) =>
        GetOrCreateSessionCore(modelPath, variant: null);

    /// <inheritdoc />
    public InferenceSession GetOrCreateSession(string modelPath, string variant) =>
        GetOrCreateSessionCore(modelPath, variant);

    /// <inheritdoc />
    public SessionLease AcquireSession(string modelPath, string? variant = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // The scope is entered before the entry is leased, so the drain that disposes retired
        // sessions — which takes the write lock and therefore waits for this scope — can never
        // free a session this method is about to hand out. Between the two steps another thread
        // can still retire the entry (its lease count is not up yet); retirement only defers the
        // disposal to that drain, so the worst case is a session rebuilt once more, never a
        // use-after-free.
        IDisposable scope = EnterInferenceScope();
        try
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                NamespaceCache cache = variant is null ? _defaultSessions : _upscaleSessions;
                SessionCacheKey key = new(Path.GetFullPath(modelPath), variant ?? string.Empty);
                bool created = false;

                // Observing the effective capacity on every acquire (and release below) is what
                // notices a resolver/config change; a change drops hints planned for the old
                // capacity and invalidates any in-flight preload instead of blocking this caller.
                int upscaleCapacity = GetEffectiveSessionCapacity();
                ObserveUpscaleCapacityLocked(upscaleCapacity);
                int capacity = variant is null ? MaxCachedSessions : upscaleCapacity;

                if (!cache.Entries.TryGetValue(key, out CacheEntry? entry))
                {
                    EvictIdleToFitLocked(cache, capacity);
                    InferenceSession session = CreateSession(key.ModelPath);
                    entry = new CacheEntry { Key = key, Session = session };
                    created = true;
                    cache.Entries[key] = entry;
                    entry.Node = cache.Lru.AddLast(key);
                    LogCacheMiss(key, cache);
                }

                TouchLru(cache, entry);
                entry.Leases++;
                return new SessionLease(entry.Session, created, () =>
                    ReleaseLease(cache, variant is null, key, entry, scope)
                );
            }
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Ends one lease: decrements the entry's lease count and, when the cache is now over
    /// capacity, trims it back. The scope is exited last and exactly once (the lease itself is
    /// idempotent), after the cache bookkeeping — which never blocks on the scope — is done.
    /// </summary>
    private void ReleaseLease(
        NamespaceCache cache,
        bool defaultNamespace,
        SessionCacheKey key,
        CacheEntry entry,
        IDisposable scope
    )
    {
        try
        {
            lock (_lock)
            {
                if (entry.Leases > 0)
                {
                    entry.Leases--;
                }

                // A released lease can leave the cache above capacity (entries held while all
                // were leased are allowed to exceed it); trim the idle excess back down.
                int upscaleCapacity = GetEffectiveSessionCapacity();
                ObserveUpscaleCapacityLocked(upscaleCapacity);
                int capacity = defaultNamespace ? MaxCachedSessions : upscaleCapacity;
                if (cache.Entries.Count > capacity)
                {
                    EvictIdleOverCapacityLocked(cache, capacity);
                }
            }
        }
        finally
        {
            scope.Dispose();
        }
    }

    private InferenceSession GetOrCreateSessionCore(string modelPath, string? variant)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            NamespaceCache cache = variant is null ? _defaultSessions : _upscaleSessions;
            SessionCacheKey key = new(Path.GetFullPath(modelPath), variant ?? string.Empty);

            if (cache.Entries.TryGetValue(key, out CacheEntry? existing))
            {
                TouchLru(cache, existing);
                return existing.Session;
            }

            EvictIdleToFitLocked(cache, CapacityFor(cache));

            // Said at Debug rather than Information: with a capacity of 1 every model switch
            // rebuilds a session, and a chapter that cycles through its candidate models does that
            // once per page. Without this line the only visible symptom is a multi-second pause
            // and a VRAM plot that falls and climbs again, which is what an operator reported.
            InferenceSession session = CreateSession(key.ModelPath);
            var entry = new CacheEntry { Key = key, Session = session };
            cache.Entries[key] = entry;
            entry.Node = cache.Lru.AddLast(key);
            LogCacheMiss(key, cache);
            return session;
        }
    }

    /// <summary>
    /// The capacity of one namespace: the default namespace is always one session; the upscale
    /// namespace follows <see cref="GetEffectiveSessionCapacity"/>. Called under
    /// <see cref="_lock"/>; the backend resolution it reaches takes only
    /// <see cref="_backendGate"/>, which never takes <see cref="_lock"/>.
    /// </summary>
    private int CapacityFor(NamespaceCache cache) =>
        ReferenceEquals(cache, _defaultSessions)
            ? MaxCachedSessions
            : GetEffectiveSessionCapacity();

    /// <summary>
    /// Moves <paramref name="entry"/> to the most-recently-used end of its namespace's list.
    /// Called under <see cref="_lock"/>.
    /// </summary>
    private static void TouchLru(NamespaceCache cache, CacheEntry entry)
    {
        if (entry.Node is not null)
        {
            cache.Lru.Remove(entry.Node);
            entry.Node = cache.Lru.AddLast(entry.Key);
        }
    }

    /// <summary>
    /// Retires idle entries until the cache holds fewer than <paramref name="capacity"/> sessions,
    /// making room for the entry the caller is about to add. Leased entries are skipped even at
    /// capacity: a session a caller is running on is not eviction material, and when every entry
    /// is leased the cache is allowed to exceed capacity until a lease is released (or a later
    /// acquire finds an idle one). Called under <see cref="_lock"/>.
    /// </summary>
    private void EvictIdleToFitLocked(NamespaceCache cache, int capacity)
    {
        while (cache.Entries.Count >= capacity)
        {
            if (!TryEvictOldestIdleLocked(cache))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Retires idle entries until the cache holds at most <paramref name="capacity"/> sessions.
    /// Called under <see cref="_lock"/>, after leases have been released or entries added.
    /// </summary>
    private void EvictIdleOverCapacityLocked(NamespaceCache cache, int capacity)
    {
        while (cache.Entries.Count > capacity)
        {
            if (!TryEvictOldestIdleLocked(cache))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Retires one eviction candidate and returns false when there is no idle candidate (every
    /// entry leased), which tells the callers above to stop rather than dispose a session a caller
    /// is running on. Candidate order is chosen by
    /// <see cref="TrySelectEvictionCandidateLocked"/>. Called under <see cref="_lock"/>.
    /// </summary>
    private bool TryEvictOldestIdleLocked(NamespaceCache cache)
    {
        if (
            !TrySelectEvictionCandidateLocked(
                cache,
                skipKey: null,
                out LinkedListNode<SessionCacheKey>? selectedNode,
                out CacheEntry? selectedEntry
            )
        )
        {
            return false;
        }

        EvictEntryLocked(cache, selectedNode!, selectedEntry!);
        return true;
    }

    /// <summary>
    /// Selects the next eviction candidate from <paramref name="cache"/> without removing or
    /// retiring it, skipping <paramref name="skipKey"/> when supplied. The default namespace keeps
    /// pure LRU. The upscale namespace consults the upcoming-use hints: an idle entry with no
    /// upcoming hint is preferred before any hinted idle entry, even when the hinted one is older;
    /// when every idle candidate is hinted, the one whose next use is farthest away (largest
    /// distance) wins, with LRU order breaking ties. Leased entries and the skipped protected key
    /// are never candidates. With no hints set the comparison has no hinted keys, so this reduces to
    /// pure LRU order. Returns false when there is no candidate. Called under <see cref="_lock"/>.
    /// </summary>
    private bool TrySelectEvictionCandidateLocked(
        NamespaceCache cache,
        SessionCacheKey? skipKey,
        out LinkedListNode<SessionCacheKey>? selectedNode,
        out CacheEntry? selectedEntry
    )
    {
        selectedNode = null;
        selectedEntry = null;

        if (ReferenceEquals(cache, _upscaleSessions) && _upscaleHints.Count > 0)
        {
            LinkedListNode<SessionCacheKey>? farthestHintedNode = null;
            CacheEntry? farthestHintedEntry = null;
            int farthestDistance = int.MinValue;

            for (
                LinkedListNode<SessionCacheKey>? node = cache.Lru.First;
                node is not null;
                node = node.Next
            )
            {
                if (
                    (skipKey is { } skip && node.Value == skip)
                    || !cache.Entries.TryGetValue(node.Value, out CacheEntry? candidate)
                    || candidate.Leases != 0
                )
                {
                    continue;
                }

                if (!_upscaleHints.TryGetValue(node.Value, out UpscaleHint hint))
                {
                    // First unhinted idle entry in LRU order is the oldest of its class, and
                    // every unhinted candidate beats every hinted one: stop here.
                    selectedNode = node;
                    selectedEntry = candidate;
                    break;
                }

                if (farthestHintedEntry is null || hint.Distance > farthestDistance)
                {
                    farthestHintedNode = node;
                    farthestHintedEntry = candidate;
                    farthestDistance = hint.Distance;
                }
            }

            if (selectedNode is null)
            {
                selectedNode = farthestHintedNode;
                selectedEntry = farthestHintedEntry;
            }
        }
        else
        {
            for (
                LinkedListNode<SessionCacheKey>? node = cache.Lru.First;
                node is not null;
                node = node.Next
            )
            {
                if (skipKey is { } skip && node.Value == skip)
                {
                    continue;
                }

                if (
                    cache.Entries.TryGetValue(node.Value, out CacheEntry? candidate)
                    && candidate.Leases == 0
                )
                {
                    selectedNode = node;
                    selectedEntry = candidate;
                    break;
                }
            }
        }

        return selectedNode is not null && selectedEntry is not null;
    }

    /// <summary>
    /// Removes one selected entry from <paramref name="cache"/> and retires its session. Called
    /// under <see cref="_lock"/>.
    /// </summary>
    private void EvictEntryLocked(
        NamespaceCache cache,
        LinkedListNode<SessionCacheKey> node,
        CacheEntry entry
    )
    {
        cache.Entries.Remove(node.Value);
        cache.Lru.Remove(node);
        entry.Node = null;

        logger.LogInformation(
            "Evicting least recently used session ({Model}, variant {Variant}) to free GPU memory; {Namespace} capacity was reached",
            Path.GetFileName(node.Value.ModelPath),
            node.Value.Variant.Length == 0 ? "-" : node.Value.Variant,
            ReferenceEquals(cache, _defaultSessions) ? "default" : "upscale"
        );

        // Retired rather than disposed here: eviction runs while the evicting caller may hold a
        // read scope, and the write lock a synchronous dispose needs would deadlock the same
        // thread.
        RetireLocked(entry.Session);
    }

    /// <summary>
    /// Retires the oldest idle upscale entry that has no upcoming-use hint. Preload only removes
    /// entries from this narrower set: a hinted idle entry is about to be used and a leased one is
    /// being run on, so neither is eviction material for speculative work. Called under
    /// <see cref="_lock"/>.
    /// </summary>
    private bool TryEvictOldestUnhintedIdleLocked(NamespaceCache cache)
    {
        for (
            LinkedListNode<SessionCacheKey>? node = cache.Lru.First;
            node is not null;
            node = node.Next
        )
        {
            if (
                !cache.Entries.TryGetValue(node.Value, out CacheEntry? candidate)
                || candidate.Leases != 0
                || _upscaleHints.ContainsKey(node.Value)
            )
            {
                continue;
            }

            EvictEntryLocked(cache, node, candidate);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Whether the upscale cache has room for one preloaded entry without evicting anything
    /// protected: either a free slot exists or enough unhinted idle entries exist to make one.
    /// Hinted and leased entries are protected, so a cache full of them reports false and the
    /// preload is skipped. Called under <see cref="_lock"/>.
    /// </summary>
    private bool CanFitPreloadLocked(NamespaceCache cache, int capacity)
    {
        int needed = cache.Entries.Count - capacity + 1;
        if (needed <= 0)
        {
            return true;
        }

        int available = 0;
        foreach (CacheEntry entry in cache.Entries.Values)
        {
            if (entry.Leases == 0 && !_upscaleHints.ContainsKey(entry.Key))
            {
                available++;
                if (available >= needed)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void LogCacheMiss(SessionCacheKey key, NamespaceCache cache) =>
        logger.LogDebug(
            "Session cache miss for {Model} (variant {Variant}); building one ({Namespace} namespace, currently cached: {Cached}).",
            Path.GetFileName(key.ModelPath),
            key.Variant.Length == 0 ? "-" : key.Variant,
            ReferenceEquals(cache, _defaultSessions) ? "default" : "upscale",
            cache.Entries.Count
        );

    /// <inheritdoc />
    public long UpscaleSessionHintEpoch
    {
        get
        {
            lock (_lock)
            {
                return _hintEpoch;
            }
        }
    }

    /// <summary>
    /// The current normalized upscale hints in distance order. Exposed internally for tests so
    /// they can assert normalization, deduplication and ordering without reflecting into the
    /// dictionary.
    /// </summary>
    internal IReadOnlyList<SessionUseHint> GetUpscaleSessionHints()
    {
        lock (_lock)
        {
            List<SessionUseHint> hints = new(_orderedUpscaleHints.Count);
            foreach (SessionCacheKey key in _orderedUpscaleHints)
            {
                if (_upscaleHints.TryGetValue(key, out UpscaleHint hint))
                {
                    hints.Add(new SessionUseHint(key.ModelPath, key.Variant, hint.Distance));
                }
            }

            return hints;
        }
    }

    /// <inheritdoc />
    public void SetUpscaleSessionHints(IReadOnlyList<SessionUseHint> hints)
    {
        ArgumentNullException.ThrowIfNull(hints);

        List<SessionCacheKey> orderedKeys = [];
        Dictionary<SessionCacheKey, int> distances = new();
        foreach (SessionUseHint hint in hints)
        {
            if (hint is null || string.IsNullOrWhiteSpace(hint.ModelPath))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(hint.ModelPath);
            }
            catch (Exception ex)
                when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            var key = new SessionCacheKey(fullPath, hint.Variant ?? string.Empty);
            if (!distances.TryGetValue(key, out int existing))
            {
                orderedKeys.Add(key);
                distances[key] = hint.Distance;
            }
            else if (hint.Distance < existing)
            {
                // The same upcoming session named more than once is as near as its nearest use.
                distances[key] = hint.Distance;
            }
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            Dictionary<SessionCacheKey, UpscaleHint> next = new();
            foreach (SessionCacheKey key in orderedKeys)
            {
                long generation = _upscaleHints.TryGetValue(key, out UpscaleHint existing)
                    ? existing.Generation
                    : ++_nextHintGeneration;
                next[key] = new UpscaleHint(distances[key], generation);
            }

            _upscaleHints.Clear();
            foreach (KeyValuePair<SessionCacheKey, UpscaleHint> pair in next)
            {
                _upscaleHints[pair.Key] = pair.Value;
            }

            _orderedUpscaleHints.Clear();
            // Stable ordering keeps the caller's order for equal distances.
            _orderedUpscaleHints.AddRange(orderedKeys.OrderBy(key => distances[key]));
            _hintRefreshVersion++;

            if (
                _preloadCts is { } preloadCts
                && _preloadKey is { } preloadKey
                && !next.ContainsKey(preloadKey)
            )
            {
                // The refreshed plan no longer includes what was being preloaded.
                CancelPreloadLocked(preloadCts);
            }
        }
    }

    /// <inheritdoc />
    public void ClearUpscaleSessionHints()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            ClearUpscaleHintsLocked();
        }
    }

    /// <summary>
    /// Drops every hint, bumps the epoch and cancels an in-flight preload. Called under
    /// <see cref="_lock"/>. Cancelling the linked source is safe under the lock: our preload
    /// registers no callbacks on its token (the linked source only observes the caller's token),
    /// so <see cref="CancellationTokenSource.Cancel()"/> cannot run arbitrary code inline.
    /// </summary>
    private void ClearUpscaleHintsLocked()
    {
        _upscaleHints.Clear();
        _orderedUpscaleHints.Clear();
        _hintRefreshVersion++;
        _hintEpoch++;

        if (_preloadCts is { } preloadCts)
        {
            CancelPreloadLocked(preloadCts);
        }
    }

    private void CancelPreloadLocked(CancellationTokenSource preloadCts)
    {
        try
        {
            preloadCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The preload completed and disposed its source before this cancel reached it; its
            // epoch/state check already handled any result it built.
        }
    }

    /// <summary>
    /// Tracks the effective upscale capacity seen by foreground acquires/releases and preload.
    /// The first observation only records the value; a later change clears hints planned for the
    /// old capacity and invalidates any preload built against it. Foreground acquires are never
    /// blocked: the existing eviction/trim path handles the capacity difference. Called under
    /// <see cref="_lock"/>.
    /// </summary>
    private void ObserveUpscaleCapacityLocked(int capacity)
    {
        if (_lastObservedUpscaleCapacity == capacity)
        {
            return;
        }

        if (_lastObservedUpscaleCapacity is not null)
        {
            ClearUpscaleHintsLocked();
        }

        _lastObservedUpscaleCapacity = capacity;
    }

    /// <inheritdoc />
    public bool TryPreloadUpscaleSession(
        string modelPath,
        string variant,
        CancellationToken cancellationToken = default
    )
    {
        if (
            _disposed
            || !config.Value.PreloadSessions
            || cancellationToken.IsCancellationRequested
            || string.IsNullOrWhiteSpace(modelPath)
        )
        {
            return false;
        }

        GpuBackend backend = PreloadBackendOverride is { } backendOverride
            ? backendOverride()
            : GetEffectiveBackend();
        if (backend != GpuBackend.CUDA)
        {
            return false;
        }

        if (GetEffectiveSessionCapacity() <= 1)
        {
            return false;
        }

        SessionCacheKey key;
        try
        {
            key = new SessionCacheKey(Path.GetFullPath(modelPath), variant ?? string.Empty);
        }
        catch (Exception ex)
            when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        // One preload at a time; a foreground acquire never looks at this flag and never waits.
        if (Interlocked.CompareExchange(ref _preloadInProgress, 1, 0) != 0)
        {
            return false;
        }

        CancellationTokenSource? linkedCts = null;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            CancellationToken preloadToken = linkedCts.Token;

            long epoch;
            long keyGeneration;
            long hintRefreshVersion;
            bool hintedAtStart;
            lock (_lock)
            {
                if (_disposed)
                {
                    return false;
                }

                int capacity = GetEffectiveSessionCapacity();
                ObserveUpscaleCapacityLocked(capacity);
                if (capacity <= 1)
                {
                    return false;
                }

                if (_upscaleSessions.Entries.ContainsKey(key))
                {
                    // Already resident: nothing to build, and the return contract is "built and
                    // inserted", so report false.
                    return false;
                }

                if (!CanFitPreloadLocked(_upscaleSessions, capacity))
                {
                    // Full of protected sessions (leased or hinted/upcoming): never evict those
                    // for speculative work.
                    return false;
                }

                // Hints are advisory: an explicit preload for a key not currently in the plan is
                // still allowed. A key hinted at the start must keep the same hint entry; a key
                // absent at start is only discarded if a refresh during the build still omits it.
                hintedAtStart = _upscaleHints.TryGetValue(key, out UpscaleHint hint);
                epoch = _hintEpoch;
                hintRefreshVersion = _hintRefreshVersion;
                keyGeneration = hintedAtStart ? hint.Generation : 0;
                _preloadCts = linkedCts;
                _preloadKey = key;
            }

            if (preloadToken.IsCancellationRequested)
            {
                return false;
            }

            InferenceSession created;
            try
            {
                // Never hold _lock across session creation (or provider resolution): ORT init is
                // slow, and a foreground AcquireSession must be able to proceed concurrently.
                created = PreloadSessionCreatorOverride is { } creator
                    ? creator(key.ModelPath)
                    : CreateSession(key.ModelPath);
            }
            catch (Exception ex)
            {
                // Preload is optional and must never fail inference; the foreground caller that
                // actually needs this session will report any real build failure.
                logger.LogDebug(
                    ex,
                    "Preloading upscale session ({Model}, variant {Variant}) failed; continuing without it.",
                    Path.GetFileName(key.ModelPath),
                    key.Variant.Length == 0 ? "-" : key.Variant
                );
                return false;
            }

            InferenceSession? discard = null;
            bool inserted = false;
            lock (_lock)
            {
                int capacity = GetEffectiveSessionCapacity();
                ObserveUpscaleCapacityLocked(capacity);

                if (
                    _disposed
                    || preloadToken.IsCancellationRequested
                    || _hintEpoch != epoch
                    || capacity <= 1
                )
                {
                    discard = created;
                }
                else if (
                    hintedAtStart
                    && (
                        !_upscaleHints.TryGetValue(key, out UpscaleHint currentHint)
                        || currentHint.Generation != keyGeneration
                    )
                )
                {
                    // The hint that justified this preload was removed (or removed and re-added)
                    // while the session was being built.
                    discard = created;
                }
                else if (
                    hintRefreshVersion != _hintRefreshVersion
                    && !_upscaleHints.ContainsKey(key)
                )
                {
                    // The plan was refreshed during the build and no longer lists this key.
                    discard = created;
                }
                else if (_upscaleSessions.Entries.ContainsKey(key))
                {
                    // A foreground acquisition won the race and built this key while we were
                    // building; keep its session and dispose our duplicate outside the lock.
                    discard = created;
                }
                else if (!CanFitPreloadLocked(_upscaleSessions, capacity))
                {
                    discard = created;
                }
                else
                {
                    while (_upscaleSessions.Entries.Count >= capacity)
                    {
                        if (!TryEvictOldestUnhintedIdleLocked(_upscaleSessions))
                        {
                            break;
                        }
                    }

                    if (_upscaleSessions.Entries.Count >= capacity)
                    {
                        discard = created;
                    }
                    else
                    {
                        var entry = new CacheEntry { Key = key, Session = created };
                        _upscaleSessions.Entries[key] = entry;
                        entry.Node = _upscaleSessions.Lru.AddLast(key);
                        LogCacheMiss(key, _upscaleSessions);
                        inserted = true;
                    }
                }
            }

            if (discard is not null)
            {
                DisposeSession(discard, "discarded preload");
            }

            return inserted;
        }
        finally
        {
            lock (_lock)
            {
                if (linkedCts is not null)
                {
                    if (ReferenceEquals(_preloadCts, linkedCts))
                    {
                        _preloadCts = null;
                        _preloadKey = null;
                    }

                    linkedCts.Dispose();
                }
            }

            Volatile.Write(ref _preloadInProgress, 0);
        }
    }

    public void InvalidateSession(string modelPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string fullPath = Path.GetFullPath(modelPath);

        lock (_lock)
        {
            if (_disposed)
                return;

            // Every variant and every namespace: a model fault says something about the file,
            // not about one shape's session, and the engine's probe paths invalidate by model
            // path alone.
            RetireModelLocked(_defaultSessions, fullPath);
            RetireModelLocked(_upscaleSessions, fullPath);
            ClearUpscaleHintsLocked();
        }
    }

    /// <summary>
    /// Retires every entry of <paramref name="modelPath"/> from one namespace.
    /// Called under <see cref="_lock"/>.
    /// </summary>
    private void RetireModelLocked(NamespaceCache cache, string modelPath)
    {
        List<SessionCacheKey> matches =
        [
            .. cache.Entries.Keys.Where(key =>
                string.Equals(key.ModelPath, modelPath, StringComparison.Ordinal)
            ),
        ];

        foreach (SessionCacheKey key in matches)
        {
            if (cache.Entries.Remove(key, out CacheEntry? entry))
            {
                if (entry.Node is not null)
                {
                    cache.Lru.Remove(entry.Node);
                    entry.Node = null;
                }

                RetireLocked(entry.Session);
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<(string ModelPath, string Variant)> GetResidentUpscaleSessionVariants()
    {
        lock (_lock)
        {
            if (_disposed)
                return [];

            return [.. _upscaleSessions.Entries.Keys.Select(key => (key.ModelPath, key.Variant))];
        }
    }

    /// <inheritdoc />
    public int GetEffectiveSessionCapacity()
    {
        if (CapacityResolverOverride is { } resolver)
        {
            return resolver(GetEffectiveBackend());
        }

        return ResolveSessionCacheCapacity(config.Value.MaxCachedSessions, GetEffectiveBackend());
    }

    /// <summary>
    /// The capacity resolution itself, isolated so it can be tested without a CUDA device:
    /// automatic (0) is <see cref="AutoCudaSessionCacheCapacity"/> on CUDA and one everywhere
    /// else; an explicit value is honoured on CUDA (clamped to the supported range, which
    /// <see cref="UpscalerConfigValidator"/> already rejects outside of) and clamped to one
    /// elsewhere, where a second resident session doubles the per-shape buffer cache's cost for
    /// no measured gain.
    /// </summary>
    internal static int ResolveSessionCacheCapacity(int configured, GpuBackend backend)
    {
        if (backend != GpuBackend.CUDA)
        {
            return 1;
        }

        if (configured <= 0)
        {
            return AutoCudaSessionCacheCapacity;
        }

        return Math.Min(configured, Shared.Configuration.UpscalerConfig.MaxCachedSessionsSupported);
    }

    /// <summary>
    /// Removes a session from the cache's ownership and disposes it once no inference scope holds it.
    /// Called under <see cref="_lock"/>.
    /// </summary>
    private void RetireLocked(InferenceSession session)
    {
        _retired.Add(session);
        ScheduleRetiredDrain();
    }

    private void ScheduleRetiredDrain()
    {
        if (Interlocked.CompareExchange(ref _drainScheduled, 1, 0) != 0)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(
            static state => ((OnnxSessionFactory)state!).DrainRetired(),
            this
        );
    }

    private void DrainRetired()
    {
        while (true)
        {
            List<InferenceSession> batch;
            lock (_lock)
            {
                if (_retired.Count == 0)
                {
                    Volatile.Write(ref _drainScheduled, 0);
                    return;
                }

                batch = [.. _retired];
                _retired.Clear();
            }

            // The write lock waits for every read scope to drain, so nothing can be Running these.
            try
            {
                _activeExecutionLock.EnterWriteLock();
            }
            catch (ObjectDisposedException)
            {
                // Dispose() won a shutdown race: it disposed _activeExecutionLock, and it only does
                // that after it has taken the write lock itself, so every inference scope has
                // already ended and no new one can start (_disposed is set). These sessions were
                // removed from _retired by the snapshot above, so Dispose()'s own snapshot did not
                // see them; free them here, with no scope possible, instead of leaking the native
                // handles — and never surface an unhandled ObjectDisposedException on a pool thread.
                foreach (var session in batch)
                {
                    DisposeSession(session, "retired during factory disposal");
                }

                return;
            }

            try
            {
                foreach (var session in batch)
                {
                    DisposeSession(session, "retired");
                }
            }
            finally
            {
                _activeExecutionLock.ExitWriteLock();
            }
        }
    }

    private void DisposeSession(InferenceSession session, string context)
    {
        try
        {
            session.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to cleanly dispose {Context} session", context);
        }
    }

    public void InvalidateAllSessions()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lock)
        {
            if (_disposed)
                return;

            foreach (NamespaceCache cache in new[] { _defaultSessions, _upscaleSessions })
            {
                foreach (CacheEntry entry in cache.Entries.Values)
                {
                    RetireLocked(entry.Session);
                }

                cache.Entries.Clear();
                cache.Lru.Clear();
            }

            ClearUpscaleHintsLocked();
        }
    }

    /// <inheritdoc />
    public void ReleaseCachedSessions()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Reject a calling thread's own inference scope before waiting on the disposal gate: a
        // concurrent eviction may hold the gate while blocked in EnterWriteLock on that very scope,
        // so taking the gate first would deadlock instead of throwing. The interface contract
        // promises LockRecursionException for a caller that holds a scope.
        if (CallingThreadHoldsInferenceScope())
        {
            throw new LockRecursionException(
                "ReleaseCachedSessions must not be called while holding an inference scope on the calling thread; "
                    + "use InvalidateSession/InvalidateAllSessions or end the scope first."
            );
        }

        lock (_synchronousDisposeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            List<InferenceSession> batch;
            lock (_lock)
            {
                if (_disposed)
                    return;

                batch = [.. SnapshotAllLocked(), .. _retired];
                foreach (NamespaceCache cache in new[] { _defaultSessions, _upscaleSessions })
                {
                    cache.Entries.Clear();
                    cache.Lru.Clear();
                }

                _retired.Clear();
                ClearUpscaleHintsLocked();
            }

            // The interface contract requires that the caller holds no inference scope, so taking
            // the write lock here waits out only scopes on other threads and frees the sessions on
            // this thread before returning. A pending background drain just finds _retired empty
            // afterwards.
            try
            {
                _activeExecutionLock.EnterWriteLock();
            }
            catch (ObjectDisposedException)
            {
                // Dispose() raced this flush during shutdown. It takes the write lock before
                // disposing the lock, so every scope has ended and none can start; free the batch
                // here, with no scope possible, rather than throw or leak it.
                foreach (var session in batch)
                {
                    DisposeSession(session, "released during factory disposal");
                }

                return;
            }

            try
            {
                foreach (var session in batch)
                {
                    DisposeSession(session, "released");
                }
            }
            finally
            {
                _activeExecutionLock.ExitWriteLock();
            }
        }
    }

    /// <inheritdoc />
    public int EvictIdleUpscaleSessions(
        int maxToEvict,
        int keepAtLeast,
        string? protectModelPath = null,
        string? protectVariant = null
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (maxToEvict <= 0)
        {
            return 0;
        }

        keepAtLeast = Math.Max(0, keepAtLeast);

        // Best-effort protection, like preload's key normalization: an unusable path protects
        // nothing rather than failing the eviction.
        SessionCacheKey? protectedKey = null;
        if (!string.IsNullOrWhiteSpace(protectModelPath))
        {
            try
            {
                protectedKey = new SessionCacheKey(
                    Path.GetFullPath(protectModelPath),
                    protectVariant ?? string.Empty
                );
            }
            catch (Exception ex)
                when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                protectedKey = null;
            }
        }

        // Reject a scope held on the calling thread before touching the disposal gate or the cache.
        // Another eviction already waiting on that gate may be blocked in EnterWriteLock on this
        // thread's read scope, so taking the gate first would block instead of throwing; the
        // documented contract is InvalidOperationException before anything is removed. Treat a
        // disposed reader-writer lock as "no scope held" — the factory's own disposed guards handle
        // that shutdown race consistently below.
        if (CallingThreadHoldsInferenceScope())
        {
            throw new InvalidOperationException(
                "EvictIdleUpscaleSessions must not be called while holding an inference scope on the calling thread; "
                    + "use a background drain or end the scope first."
            );
        }

        lock (_synchronousDisposeGate)
        {
            if (_disposed)
            {
                return 0;
            }

            List<InferenceSession> batch = [];
            lock (_lock)
            {
                if (_disposed)
                {
                    return 0;
                }

                while (batch.Count < maxToEvict && _upscaleSessions.Entries.Count > keepAtLeast)
                {
                    if (
                        !TrySelectEvictionCandidateLocked(
                            _upscaleSessions,
                            protectedKey,
                            out LinkedListNode<SessionCacheKey>? selectedNode,
                            out CacheEntry? selectedEntry
                        )
                    )
                    {
                        break;
                    }

                    LinkedListNode<SessionCacheKey> node = selectedNode!;
                    CacheEntry entry = selectedEntry!;
                    _upscaleSessions.Entries.Remove(node.Value);
                    _upscaleSessions.Lru.Remove(node);
                    entry.Node = null;

                    logger.LogInformation(
                        "Evicting idle upscale session ({Model}, variant {Variant}) to free GPU memory for the GPU AVIF encoder.",
                        Path.GetFileName(node.Value.ModelPath),
                        node.Value.Variant.Length == 0 ? "-" : node.Value.Variant
                    );

                    // Not retired: the batch is disposed synchronously below, so the background
                    // drain must not also take it.
                    batch.Add(entry.Session);
                }
            }

            if (batch.Count == 0)
            {
                return 0;
            }

            // Scopes on other threads are waited out by the write lock; the caller's own scope was
            // rejected above, so this cannot deadlock on the calling thread.
            try
            {
                _activeExecutionLock.EnterWriteLock();
            }
            catch (ObjectDisposedException)
            {
                // Dispose() raced this eviction during shutdown: it takes the write lock before
                // disposing the lock, so no scope can be running these; free the batch here rather
                // than leak it.
                foreach (var session in batch)
                {
                    DisposeSession(session, "evicted for memory during factory disposal");
                }

                return batch.Count;
            }

            try
            {
                foreach (var session in batch)
                {
                    DisposeSession(session, "evicted for memory");
                }
            }
            finally
            {
                _activeExecutionLock.ExitWriteLock();
            }

            return batch.Count;
        }
    }

    /// <summary>
    /// Whether the calling thread currently holds a read or write inference scope. Used before the
    /// disposal gate so a caller's own scope is rejected without waiting on a gate that a concurrent
    /// synchronous flush/eviction may be holding while it waits for that same scope. A disposed
    /// lock means shutdown raced this check; report false and let the caller's disposed guards decide.
    /// </summary>
    private bool CallingThreadHoldsInferenceScope()
    {
        try
        {
            return _activeExecutionLock.IsReadLockHeld || _activeExecutionLock.IsWriteLockHeld;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Every session in every namespace, for the synchronous flush and the shutdown teardown.
    /// Called under <see cref="_lock"/>.
    /// </summary>
    private List<InferenceSession> SnapshotAllLocked()
    {
        List<InferenceSession> all = [];
        foreach (NamespaceCache cache in new[] { _defaultSessions, _upscaleSessions })
        {
            foreach (CacheEntry entry in cache.Entries.Values)
            {
                all.Add(entry.Session);
            }
        }

        return all;
    }

    public InferenceSession CreateSession(string modelPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException($"ONNX model not found: {modelPath}", modelPath);
        }

        UpscalerConfig currentConfig = config.Value;
        int deviceId = Math.Max(0, currentConfig.SelectedDeviceIndex - 1);
        bool forceCpu = ShouldUseCpuProvider(currentConfig);

        // Disposed on the way out: InferenceSession reads the options when it is constructed, and
        // SessionOptions is a SafeHandle, so leaving it to the finalizer only defers the native free.
        using SessionOptions options = new()
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableMemoryPattern = false,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };

        // The arena settings are deliberately NOT session config entries. "arena_extend_strategy" is a
        // CUDA provider option and "memory.enable_memory_arena_shrinkage" is a RunOptions key; ONNX
        // Runtime reads neither from SessionOptions, and AddSessionConfigEntry accepts unknown keys, so
        // setting them here was a silent no-op (verified against ORT 1.29: inference_session.cc never
        // looks either up). The extension strategy is passed to the CUDA provider below; the shrinkage
        // is applied where a RunOptions is already in play (SplitDetectionService), and the upscaler
        // does not need it at all — it releases the whole session at the chapter boundary and whenever
        // the tile shape changes, which frees the arena outright rather than shrinking it.

        if (forceCpu)
        {
            logger.LogInformation(
                "Creating ONNX session for {Model} using CPU execution provider.",
                Path.GetFileName(modelPath)
            );
            return new InferenceSession(modelPath, options);
        }

        // Attach the provider GetEffectiveBackend resolved, rather than probing Auto again here. The
        // engine identity, the calibration fingerprint and the fp16 choice all describe that one
        // resolution; a second, independent probe let a session run on a provider the resolution had
        // rejected or had not yet accepted, so pages could be produced by one backend under another's
        // identity and blended into one chapter.
        GpuBackend effectiveBackend = GetEffectiveBackend();
        bool gpuConfigured =
            effectiveBackend != GpuBackend.CPU
            && TryConfigureGpuProvider(
                options,
                effectiveBackend,
                deviceId,
                Path.GetFileName(modelPath)
            );

        try
        {
            return new InferenceSession(modelPath, options);
        }
        catch (Exception ex) when (gpuConfigured)
        {
            logger.LogWarning(
                ex,
                "Failed to initialize ONNX session with hardware acceleration for {Model}. Falling back to CPU.",
                Path.GetFileName(modelPath)
            );

            // Fallback cleanly to CPU
            using SessionOptions cpuOptions = new()
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                EnableMemoryPattern = false,
            };
            return new InferenceSession(modelPath, cpuOptions);
        }
    }

    /// <summary>
    /// Decides whether the session is built CPU-only, without ever trying a GPU provider.
    /// <para>
    /// <see cref="GpuBackend.CPU"/> is a first-class choice and <see cref="GetEffectiveBackend"/>
    /// reports it as CPU, so it has to reach the CPU path here too. Without the explicit case it
    /// matched no branch in <see cref="TryConfigureGpuProvider"/> and fell through to the Auto
    /// discovery block, which attaches CUDA or WebGPU — the opposite of what the setting is
    /// recommended for (running the models the GPU EP mis-executes), while the engine identity and
    /// the logs still said CPU.
    /// </para>
    /// </summary>
    internal static bool ShouldUseCpuProvider(UpscalerConfig currentConfig) =>
        currentConfig.UseCPU
        || currentConfig.SelectedDeviceIndex <= 0
        || currentConfig.PreferredGpuBackend == GpuBackend.CPU;

    /// <summary>
    /// The ONNX Runtime status text that means a provider is definitively absent rather than merely
    /// not ready: it is not compiled into this build, or its provider shared library cannot be
    /// loaded. Both are permanent for the process, so a probe that sees one must latch the negative
    /// availability instead of being re-probed on <see cref="BackendTransientRetryInterval"/>.
    /// <para>
    /// This is needed because the CUDA probe is the one provider ORT reports through a return status
    /// rather than a missing export: the shipped CPU build exposes the OrtApi entry point (so no
    /// <see cref="EntryPointNotFoundException"/>) and answers
    /// "CUDA execution provider is not enabled in this build." — which, classed as an ordinary
    /// failure, left the provider re-probed once a minute for the process lifetime. Deliberately
    /// narrow: every other status, including a driver that is not ready yet, stays transient.
    /// </para>
    /// </summary>
    internal static bool IsAbsentProviderStatus(string message) =>
        message.Contains("not enabled in this build", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Failed to load shared library", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Attaches the provider <see cref="GetEffectiveBackend"/> resolved to the session options.
    /// <para>
    /// The backend is already concrete and normalised: <see cref="ResolveEffectiveBackend"/> ran the
    /// Auto discovery and collapsed the legacy aliases (ROCm/XPU to WebGPU, CUDA_12_8 to CUDA), so it
    /// is never <see cref="GpuBackend.Auto"/>. Re-running that discovery here is what let the session
    /// and the advertised backend diverge.
    /// </para>
    /// </summary>
    private bool TryConfigureGpuProvider(
        SessionOptions options,
        GpuBackend backend,
        int deviceId,
        string modelName
    ) =>
        backend switch
        {
            GpuBackend.WebGPU => TryConfigureWebGpu(options, deviceId, modelName),
            GpuBackend.CUDA => TryConfigureCuda(options, deviceId, modelName),
            GpuBackend.DirectML => TryConfigureDirectML(options, deviceId, modelName),
            GpuBackend.OpenVINO => TryConfigureOpenVino(options, deviceId, modelName),
            GpuBackend.MIGraphX => TryConfigureMIGraphX(options, deviceId, modelName),
            // CPU attaches nothing; anything else (Auto) cannot reach here through ResolveEffectiveBackend.
            _ => false,
        };

    /// <summary>
    ///     The CUDA execution-provider options for a session on <paramref name="deviceId" />.
    ///     <para>
    ///     <c>arena_extend_strategy=kSameAsRequested</c> stops the BFC arena's default doubling from
    ///     reserving far more VRAM than a run asks for. <c>prefer_nhwc</c> is passed explicitly as
    ///     <c>1</c> or <c>0</c> — never omitted — so a session's numerics and memory footprint do not
    ///     depend on the cuDNN default, and both the session and the provider probes built through
    ///     <see cref="TryConfigureCuda" /> use the same resolved value.
    ///     </para>
    /// </summary>
    internal static Dictionary<string, string> BuildCudaProviderOptions(
        UpscalerConfig currentConfig,
        int deviceId
    ) =>
        new()
        {
            ["device_id"] = deviceId.ToString(CultureInfo.InvariantCulture),
            ["arena_extend_strategy"] = "kSameAsRequested",
            ["prefer_nhwc"] = currentConfig.CudaPreferNhwc ? "1" : "0",
        };

    private bool TryConfigureCuda(SessionOptions options, int deviceId, string modelName)
    {
        if (_cudaAvailable == false)
        {
            return false;
        }

        try
        {
            logger.LogDebug(
                "Configuring CUDA execution provider (device {DeviceId}, prefer_nhwc {PreferNhwc}) for {Model}",
                deviceId,
                config.Value.CudaPreferNhwc,
                modelName
            );

            // The BFC arena's default extension strategy doubles each allocation, so a run can reserve
            // far more VRAM than it asks for. kSameAsRequested allocates what was requested; it is a
            // provider option, which is why it is passed here and not through
            // SessionOptions.AddSessionConfigEntry (see CreateSession).
            Dictionary<string, string> providerOptions = BuildCudaProviderOptions(
                config.Value,
                deviceId
            );
            CudaProviderOptionsForTests?.Invoke(providerOptions);
            using var cudaOptions = new OrtCUDAProviderOptions();
            cudaOptions.UpdateOptions(providerOptions);
            options.AppendExecutionProvider_CUDA(cudaOptions);
            _cudaAvailable = true;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            logger.LogDebug(
                "CUDA execution provider entry point not found in this ONNX Runtime build."
            );
            _cudaAvailable = false;
            return false;
        }
        catch (DllNotFoundException)
        {
            logger.LogDebug("CUDA runtime libraries not found on this system.");
            _cudaAvailable = false;
            return false;
        }
        catch (Exception ex)
            when (ex is OnnxRuntimeException onnx && IsAbsentProviderStatus(onnx.Message))
        {
            // The CPU build answers through the OrtApi entry point rather than a missing export, so
            // "not enabled in this build" arrives here as an OnnxRuntimeException; a build that has
            // the EP but not its provider library reports the same way with "Failed to load shared
            // library". Neither changes while the process runs, so it latches.
            logger.LogDebug(
                ex,
                "CUDA execution provider is absent from this ONNX Runtime build or host."
            );
            _cudaAvailable = false;
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to append CUDA execution provider. Will try next provider or CPU fallback."
            );
            // Not latched: unlike a missing entry point or library, this failure does not say the
            // provider is absent — a driver that is not ready yet at boot produces it, and the next
            // session creation re-probes and can attach the provider once it is. Latching here is
            // what pinned a boot-time blip to CPU for the whole process.
            MarkProbeTransient();
            return false;
        }
    }

    private bool TryConfigureOpenVino(SessionOptions options, int deviceId, string modelName)
    {
        if (_openVinoAvailable == false)
        {
            return false;
        }

        try
        {
            string targetDevice = deviceId > 0 ? $"GPU.{deviceId}" : "GPU";
            logger.LogDebug(
                "Configuring OpenVINO execution provider ({Device}) for {Model}",
                targetDevice,
                modelName
            );
            options.AppendExecutionProvider_OpenVINO(targetDevice);
            _openVinoAvailable = true;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            logger.LogDebug(
                "OpenVINO execution provider entry point not found in this ONNX Runtime build."
            );
            _openVinoAvailable = false;
            return false;
        }
        catch (DllNotFoundException)
        {
            logger.LogDebug("OpenVINO runtime libraries not found on this system.");
            _openVinoAvailable = false;
            return false;
        }
        catch (Exception ex)
            when (ex is OnnxRuntimeException onnx && IsAbsentProviderStatus(onnx.Message))
        {
            // A provider compiled in but whose shared library cannot be loaded reports this way; a
            // missing export is the EntryPointNotFoundException above. Both are permanent.
            logger.LogDebug(
                ex,
                "OpenVINO execution provider is absent from this ONNX Runtime build or host."
            );
            _openVinoAvailable = false;
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to append OpenVINO execution provider. Will try next provider or CPU fallback."
            );
            // Not latched — see the CUDA probe for why a plain failure is not an absence verdict.
            MarkProbeTransient();
            return false;
        }
    }

    private bool TryConfigureMIGraphX(SessionOptions options, int deviceId, string modelName)
    {
        if (_migraphxAvailable == false)
        {
            return false;
        }

        try
        {
            logger.LogDebug(
                "Configuring MIGraphX execution provider (device {DeviceId}) for {Model}",
                deviceId,
                modelName
            );
            options.AppendExecutionProvider_MIGraphX(deviceId);
            _migraphxAvailable = true;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            logger.LogDebug(
                "MIGraphX execution provider entry point not found in this ONNX Runtime build."
            );
            _migraphxAvailable = false;
            return false;
        }
        catch (DllNotFoundException)
        {
            logger.LogDebug("MIGraphX runtime libraries not found on this system.");
            _migraphxAvailable = false;
            return false;
        }
        catch (Exception ex)
            when (ex is OnnxRuntimeException onnx && IsAbsentProviderStatus(onnx.Message))
        {
            // A provider compiled in but whose shared library cannot be loaded reports this way; a
            // missing export is the EntryPointNotFoundException above. Both are permanent.
            logger.LogDebug(
                ex,
                "MIGraphX execution provider is absent from this ONNX Runtime build or host."
            );
            _migraphxAvailable = false;
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to append MIGraphX execution provider. Will try next provider or CPU fallback."
            );
            // Not latched — see the CUDA probe for why a plain failure is not an absence verdict.
            MarkProbeTransient();
            return false;
        }
    }

    private bool TryConfigureDirectML(SessionOptions options, int deviceId, string modelName)
    {
        if (_directMlAvailable == false)
        {
            return false;
        }

        try
        {
            logger.LogDebug(
                "Configuring DirectML execution provider (device {DeviceId}) for {Model}",
                deviceId,
                modelName
            );
            options.AppendExecutionProvider_DML(deviceId);
            _directMlAvailable = true;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            logger.LogDebug(
                "DirectML execution provider entry point not found in this ONNX Runtime build."
            );
            _directMlAvailable = false;
            return false;
        }
        catch (DllNotFoundException)
        {
            logger.LogDebug("DirectML runtime libraries not found on this system.");
            _directMlAvailable = false;
            return false;
        }
        catch (Exception ex)
            when (ex is OnnxRuntimeException onnx && IsAbsentProviderStatus(onnx.Message))
        {
            // A provider compiled in but whose shared library cannot be loaded reports this way; a
            // missing export is the EntryPointNotFoundException above. Both are permanent.
            logger.LogDebug(
                ex,
                "DirectML execution provider is absent from this ONNX Runtime build or host."
            );
            _directMlAvailable = false;
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to append DirectML execution provider. Will try CPU fallback."
            );
            // Not latched — see the CUDA probe for why a plain failure is not an absence verdict.
            MarkProbeTransient();
            return false;
        }
    }

    private bool TryConfigureWebGpu(SessionOptions options, int deviceId, string modelName)
    {
        try
        {
            var env = OrtEnv.Instance();
            if (!_webGpuRegistered)
            {
                lock (WebGpuInitLock)
                {
                    if (!_webGpuRegistered)
                    {
                        string libPath = WebGpuEp.GetLibraryPath();
                        if (File.Exists(libPath))
                        {
                            env.RegisterExecutionProviderLibrary("webgpu_ep", libPath);
                            _webGpuRegistered = true;
                        }
                        else
                        {
                            logger.LogWarning("WebGPU library not found at: {LibPath}", libPath);
                            return false;
                        }
                    }
                }
            }

            OrtEpDevice? webGpuDevice = null;
            int foundIndex = 0;
            foreach (var d in env.GetEpDevices())
            {
                if (d.EpName == WebGpuEp.GetEpName())
                {
                    if (foundIndex == deviceId)
                    {
                        webGpuDevice = d;
                        break;
                    }
                    foundIndex++;
                }
            }

            if (webGpuDevice is null && foundIndex > 0)
            {
                foreach (var d in env.GetEpDevices())
                {
                    if (d.EpName == WebGpuEp.GetEpName())
                    {
                        webGpuDevice = d;
                        break;
                    }
                }
            }

            if (webGpuDevice is null)
            {
                logger.LogWarning("No WebGPU compatible device found for {Model}.", modelName);
                // Unknown rather than absent: the device list can be empty because the driver is
                // not ready yet. Marking it lets a CPU resolution it caused be retried instead of
                // latched — this probe has no negative availability flag, so a later session
                // creation re-probes anyway and could attach WebGPU while GetEffectiveBackend()
                // still said CPU.
                MarkProbeTransient();
                return false;
            }

            logger.LogDebug(
                "Configuring WebGPU execution provider ({Device}) for {Model}",
                webGpuDevice.EpName,
                modelName
            );

            var webGpuOptions = new Dictionary<string, string>
            {
                { "storageBufferCacheMode", "simple" },
                { "defaultBufferCacheMode", "simple" },
                { "uniformBufferCacheMode", "simple" },
            };

            options.AppendExecutionProvider(env, new[] { webGpuDevice }, webGpuOptions);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to append WebGPU execution provider. Will try next provider or CPU fallback."
            );
            // Not latched — see the CUDA probe for why a plain failure is not an absence verdict.
            // This was the one probe the un-latching missed, so a WebGPU failure latched CPU for
            // the process while CreateSession kept re-probing and could attach GPU sessions under
            // the CPU identity.
            MarkProbeTransient();
            return false;
        }
    }

    /// <summary>
    /// The provider this process has abandoned because it could not run the models. The resolution
    /// below skips it, so <see cref="DemoteBackend"/> is the only writer and re-resolution cannot
    /// land on it again.
    /// </summary>
    private GpuBackend? _abandonedBackend;

    public GpuBackend GetEffectiveBackend()
    {
        // Cached once the answer is final. The probe below builds a SessionOptions and asks the
        // runtime to attach each candidate provider, which is real work — and it once ran on every
        // call, i.e. once per page through the calibrator's fingerprint. The answer is final while
        // the configuration is a fixed snapshot (IOptions, not IOptionsMonitor) and neither the
        // accelerator nor the runtime changes underneath it — except when a probe failed without an
        // absence verdict (a driver not ready at boot). Such a resolution is not an answer: on the
        // Auto path it can have skipped a higher-priority provider (CUDA blips, so WebGPU is
        // resolved), so it is provisional whether it landed on CPU or on a lower provider. Retrying
        // it on the interval below keeps the engine identity, the calibration fingerprint and the
        // fp16 resolution off a backend that nothing but bad timing chose, and — because
        // CreateSession attaches this same resolution rather than probing again — keeps the backend a
        // session runs on equal to the one they advertise. A mid-process change resets the spool of
        // the task being streamed, which is correct: the pages really would have been upscaled by a
        // different backend.
        lock (_backendGate)
        {
            if (
                _resolvedBackend is { } resolved
                && (
                    !_backendResolutionWasTransient
                    || DateTime.UtcNow - _lastBackendResolutionUtc < BackendTransientRetryInterval
                )
            )
            {
                return resolved;
            }

            _probeWasTransient = false;
            GpuBackend backend = ResolveEffectiveBackend();
            _lastBackendResolutionUtc = DateTime.UtcNow;
            // Provisional whenever any candidate was skipped for a transient reason, not only when
            // the fallback reached CPU: the skipped provider can recover, and latching the lower one
            // would pin both the advertised backend and (now) the session to it for the process.
            _backendResolutionWasTransient = _probeWasTransient;
            _resolvedBackend = backend;
            return backend;
        }
    }

    public GpuBackend DemoteBackend(GpuBackend failed)
    {
        GpuBackend unchanged = failed;
        bool demoted = false;
        lock (_backendGate)
        {
            if (
                failed == GpuBackend.CPU
                || _abandonedBackend is not null
                || _resolvedBackend != failed
            )
            {
                unchanged = _resolvedBackend ?? failed;
            }
            else
            {
                _abandonedBackend = failed;
                // Clearing the cache is what makes the next resolution treat the abandoned provider
                // as absent; the other two flags describe a probe that may recover, which is not
                // this case.
                _resolvedBackend = null;
                _backendResolutionWasTransient = false;
                _probeWasTransient = false;
                demoted = true;
            }
        }

        if (!demoted)
        {
            // Even a no-op demotion invalidates hint/preload state (the caller is reporting a
            // provider failure); done after _backendGate so the _lock -> _backendGate order that
            // GetEffectiveBackend's callers rely on is never inverted.
            lock (_lock)
            {
                if (!_disposed)
                {
                    ClearUpscaleHintsLocked();
                }
            }

            return unchanged;
        }

        // Sessions built on the abandoned provider are useless for the next page and hold the memory
        // this change is not about; released before the next resolution so nothing is attached twice.
        ReleaseCachedSessions();

        GpuBackend next = GetEffectiveBackend();
        logger.LogWarning(
            "The {Abandoned} execution provider could not run these models on a real page; abandoning "
                + "it for the rest of the process. The next page runs on {Next}.",
            failed,
            next
        );
        return next;
    }

    private GpuBackend ResolveEffectiveBackend()
    {
        UpscalerConfig currentConfig = config.Value;
        if (currentConfig.UseCPU || currentConfig.SelectedDeviceIndex <= 0)
        {
            return GpuBackend.CPU;
        }

        GpuBackend backend = currentConfig.PreferredGpuBackend;
#pragma warning disable CS0618
        if (backend is GpuBackend.ROCm or GpuBackend.ROCm_GFX120X or GpuBackend.XPU)
        {
            backend = GpuBackend.WebGPU;
        }
        else if (backend is GpuBackend.CUDA_12_8)
        {
            backend = GpuBackend.CUDA;
        }
#pragma warning restore CS0618

        if (backend != GpuBackend.Auto)
        {
            // The preference is not a promise: appending an explicit provider can fail (a missing
            // runtime, an unsupported device) and CreateSession then silently builds a CPU session.
            // Returning the preference unverified would let the engine identity, the calibration
            // fingerprint and the logs name a backend that is not the one running — the opposite of
            // what EngineIdentity documents. The same append the Auto path probes decides it here.
            if (
                backend != _abandonedBackend
                && CanAttach(backend, Math.Max(0, currentConfig.SelectedDeviceIndex - 1))
            )
            {
                return backend;
            }

            // Said out loud, because the alternative is what an operator reported: an NVIDIA host
            // configured for CUDA ran on the CPU, and nothing above Debug said why. The per-provider
            // message that explains it ("CUDA execution provider is absent from this ONNX Runtime build
            // or host") is Debug, and the only visible symptom was that upscaling had become slow. This
            // runs once per process — GetEffectiveBackend caches the resolution — so it cannot flood.
            logger.LogInformation(
                "PreferredGpuBackend is {Preferred}, but this host cannot attach it; running on CPU.",
                backend
            );
            if (backend == GpuBackend.CUDA)
            {
                logger.LogInformation(
                    "CUDA is a build-time ONNX Runtime flavour, not a host setting: if the log above "
                        + "says the provider is absent from this build, the build is the CPU/WebGPU one. "
                        + "Build with -p:OnnxRuntimeFlavor=Cuda, or use the :latest-cuda image."
                );
            }

            return GpuBackend.CPU;
        }

        int deviceId = Math.Max(0, currentConfig.SelectedDeviceIndex - 1);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            using var testOptions = new SessionOptions();
            if (
                _abandonedBackend != GpuBackend.CUDA
                && TryConfigureCuda(testOptions, deviceId, "probe")
            )
            {
                return GpuBackend.CUDA;
            }
            if (
                _abandonedBackend != GpuBackend.WebGPU
                && TryConfigureWebGpu(testOptions, deviceId, "probe")
            )
            {
                return GpuBackend.WebGPU;
            }
            return GpuBackend.CPU;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            using var testOptions = new SessionOptions();
            if (
                _abandonedBackend != GpuBackend.WebGPU
                && TryConfigureWebGpu(testOptions, deviceId, "probe")
            )
            {
                return GpuBackend.WebGPU;
            }
            if (
                _abandonedBackend != GpuBackend.DirectML
                && TryConfigureDirectML(testOptions, deviceId, "probe")
            )
            {
                return GpuBackend.DirectML;
            }
            if (
                _abandonedBackend != GpuBackend.CUDA
                && TryConfigureCuda(testOptions, deviceId, "probe")
            )
            {
                return GpuBackend.CUDA;
            }
            return GpuBackend.CPU;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            using var testOptions = new SessionOptions();
            if (
                _abandonedBackend != GpuBackend.WebGPU
                && TryConfigureWebGpu(testOptions, deviceId, "probe")
            )
            {
                return GpuBackend.WebGPU;
            }
            return GpuBackend.CPU;
        }

        return GpuBackend.CPU;
    }

    /// <summary>
    /// Whether an explicitly configured provider can actually be attached on this host, by performing
    /// the same append <see cref="CreateSession"/> would. Unlike the Auto path, a failure here is not
    /// allowed to fall through to a provider the operator did not ask for: the session falls back to
    /// CPU, so this reports CPU too.
    /// <para>
    /// The append is what can be checked without building a session. A provider that attaches but
    /// still fails at session construction (an operator or graph the EP rejects) falls back to CPU in
    /// <see cref="CreateSession"/> and is not distinguished here.
    /// </para>
    /// </summary>
    private bool CanAttach(GpuBackend backend, int deviceId)
    {
        using var testOptions = new SessionOptions();
        return backend switch
        {
            GpuBackend.WebGPU => TryConfigureWebGpu(testOptions, deviceId, "probe"),
            GpuBackend.CUDA => TryConfigureCuda(testOptions, deviceId, "probe"),
            GpuBackend.DirectML => TryConfigureDirectML(testOptions, deviceId, "probe"),
            GpuBackend.OpenVINO => TryConfigureOpenVino(testOptions, deviceId, "probe"),
            GpuBackend.MIGraphX => TryConfigureMIGraphX(testOptions, deviceId, "probe"),
            // CPU attaches nothing; it is also what a failed append falls back to.
            _ => backend == GpuBackend.CPU,
        };
    }

    public void Dispose()
    {
        // Compare-exchanged, not checked-then-set: two threads disposing concurrently (the DI
        // container and a shutdown path) could both pass a plain check and both run the teardown,
        // double-entering the write lock below. Readers keep the plain read — the worst a torn
        // read costs them is one throw on an operation that was racing disposal anyway.
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        List<InferenceSession> sessionsToDispose;
        lock (_lock)
        {
            sessionsToDispose = [.. SnapshotAllLocked(), .. _retired];
            foreach (NamespaceCache cache in new[] { _defaultSessions, _upscaleSessions })
            {
                cache.Entries.Clear();
                cache.Lru.Clear();
            }

            _retired.Clear();
            ClearUpscaleHintsLocked();
        }

        _activeExecutionLock.EnterWriteLock();
        try
        {
            foreach (var session in sessionsToDispose)
            {
                try
                {
                    session.Dispose();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to cleanly dispose session during factory disposal"
                    );
                }
            }
        }
        finally
        {
            _activeExecutionLock.ExitWriteLock();
            _activeExecutionLock.Dispose();
        }
    }
}
