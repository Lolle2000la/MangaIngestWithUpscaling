using Microsoft.ML.OnnxRuntime;

namespace MangaIngestWithUpscaling.Shared.Services.Inference;

/// <summary>
/// A held acquisition of a cached session: the session itself, whether this acquisition built it,
/// and the inference scope plus lease count the acquisition entered. Disposing the lease ends the
/// inference scope and decrements the entry's lease count, which is what keeps an entry an
/// eviction skips while a caller is still running on it. Disposal is idempotent.
/// </summary>
public sealed class SessionLease : IDisposable
{
    private int _disposed;
    private readonly Action? _release;

    public SessionLease(InferenceSession session, bool created, Action? release)
    {
        Session = session;
        Created = created;
        _release = release;
    }

    /// <summary>The session to run. Valid until this lease is disposed.</summary>
    public InferenceSession Session { get; }

    /// <summary>
    /// True when this acquisition built the session (a cache miss). A page whose acquisition is
    /// fresh is the only page that measures its tile shape's footprint: a reused session has
    /// already allocated the shape's buffers, so whatever the device shows it gaining belongs to
    /// something else.
    /// </summary>
    public bool Created { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _release?.Invoke();
        }
    }
}

/// <summary>
/// A next-use hint for one upscale-namespace session: the key an upcoming page is expected to
/// request and how soon. <see cref="Distance"/> is lower for sooner — <c>0</c> is the page being
/// planned next. Hints are advisory only: a wrong or stale hint can at worst cost one extra
/// rebuild, never correctness.
/// </summary>
public sealed record SessionUseHint(string ModelPath, string Variant, int Distance = 0);

/// <summary>
/// Creates and caches <see cref="InferenceSession"/> instances configured with optimal
/// execution providers (CUDA for NVIDIA, WebGPU for AMD/Intel/macOS/Windows, DirectML on Windows, or CPU fallback).
/// <para>
/// The cache is split into namespaces. The <em>default</em> namespace (the one-argument
/// <see cref="GetOrCreateSession(string)"/>) holds the detector's and the calibrator's sessions
/// and keeps exactly one; the <em>upscale</em> namespace (the variant overload and
/// <see cref="AcquireSession"/>) holds the upscaler's sessions keyed by model and variant and
/// keeps <see cref="GetEffectiveSessionCapacity"/> of them. Eviction in one namespace never
/// touches the other, so the detector and the upscaler cannot evict each other's sessions for
/// the same model.
/// </para>
/// </summary>
public interface IOnnxSessionFactory : IDisposable
{
    /// <summary>
    /// Gets a cached session for the specified model path from the default namespace, or creates
    /// and caches a new one if not present. The default namespace holds one session (the
    /// detector's and the calibrator's); it is the key the callers that do not care about tile
    /// shapes use.
    /// </summary>
    InferenceSession GetOrCreateSession(string modelPath);

    /// <summary>
    /// Gets a cached session for the specified model path from the upscale namespace under
    /// <paramref name="variant"/>, or creates and caches a new one if not present. The variant
    /// identifies everything about a session that varies for one model — the padded tensor shape,
    /// the input dtype, the backend and the scale — so pages at different shapes keep their own
    /// session instead of sharing one and accumulating the execution provider's per-shape buffers.
    /// Build it with <see cref="SessionKey.ForUpscale"/>.
    /// <para>
    /// The default implementation has no variant dimension of its own and delegates to the
    /// one-argument overload, so test doubles that cache per model keep working unchanged.
    /// </para>
    /// </summary>
    InferenceSession GetOrCreateSession(string modelPath, string variant) =>
        GetOrCreateSession(modelPath);

    /// <summary>
    /// Creates a new un-cached <see cref="InferenceSession"/> for the specified model path.
    /// </summary>
    InferenceSession CreateSession(string modelPath);

    /// <summary>
    /// Invalidates and disposes the cached sessions for the specified model path — every variant
    /// and every namespace — if present.
    /// <para>
    /// The disposal is deferred to a background drain that waits for every inference scope to end,
    /// so it is safe to call from inside a scope but the memory is not necessarily free when this
    /// returns. See <see cref="ReleaseCachedSessions"/> for a synchronous alternative.
    /// </para>
    /// </summary>
    void InvalidateSession(string modelPath);

    /// <summary>
    /// Invalidates and disposes all currently cached sessions, releasing GPU VRAM back to the driver.
    /// <para>
    /// The disposal is deferred to a background drain that waits for every inference scope to end,
    /// so it is safe to call from inside a scope but the memory is not necessarily free when this
    /// returns. A caller that provably holds no scope and needs the memory gone before its next
    /// step — an out-of-memory retry, a chapter boundary — must use
    /// <see cref="ReleaseCachedSessions"/> instead.
    /// </para>
    /// </summary>
    void InvalidateAllSessions();

    /// <summary>
    /// Retires every cached session and disposes it synchronously before returning, so the device
    /// memory is actually free for the caller's next step. Flushes every namespace.
    /// <para>
    /// Only safe from a context that holds no inference scope: the implementation takes the write
    /// lock on the calling thread, and calling it under a read scope would deadlock (or throw
    /// <see cref="LockRecursionException"/>). A caller that holds a scope must use
    /// <see cref="InvalidateSession"/>/<see cref="InvalidateAllSessions"/> and let the background
    /// drain free the sessions once every scope has ended.
    /// </para>
    /// <para>
    /// The default implementation has no synchronous path available to it and simply defers to
    /// <see cref="InvalidateAllSessions"/>; test doubles and alternative factories do not have to
    /// implement it.
    /// </para>
    /// </summary>
    void ReleaseCachedSessions() => InvalidateAllSessions();

    /// <summary>
    /// Evicts up to <paramref name="maxToEvict"/> idle sessions from the <em>upscale</em> namespace
    /// and disposes them synchronously before returning, to free device memory for the caller's
    /// next step (the GPU AVIF encoder). Never touches the default namespace (the detector's and
    /// calibrator's sessions).
    /// <para>
    /// Only idle entries are candidates: an entry with an active lease (<c>Leases != 0</c>) is
    /// skipped and never disposed. The protected key — the pair of the full path of
    /// <paramref name="protectModelPath"/> and <paramref name="protectVariant"/> (or <c>""</c>) — is
    /// skipped if it is resident. Eviction stops when the upscale cache holds at most
    /// <paramref name="keepAtLeast"/> entries (the resident count includes leased and protected
    /// entries) or when there is no idle candidate left. Candidates are chosen in the existing
    /// hint-aware LRU order: unhinted idle entries first, then hinted idle entries by farthest next
    /// use, with LRU order breaking ties; hinted idle entries are evictable under memory pressure.
    /// Hints are not cleared and <see cref="UpscaleSessionHintEpoch"/> is not bumped. Returns the
    /// number of sessions evicted.
    /// </para>
    /// <para>
    /// Disposal is synchronous: every evicted session is disposed before this returns. The caller
    /// must hold no inference scope on the calling thread — the implementation takes the write
    /// lock, and a scope held on this thread makes it throw <see cref="InvalidOperationException"/>
    /// before removing anything. Scopes held on other threads are waited out by the write lock.
    /// </para>
    /// <para>
    /// The default implementation returns 0, so test doubles and alternative factories do not have
    /// to implement it.
    /// </para>
    /// </summary>
    int EvictIdleUpscaleSessions(
        int maxToEvict,
        int keepAtLeast,
        string? protectModelPath = null,
        string? protectVariant = null
    ) => 0;

    /// <summary>
    /// Resolves and returns the effective hardware accelerator backend (e.g. CUDA, WebGPU, or CPU)
    /// based on configuration and platform availability.
    /// </summary>
    Shared.Configuration.GpuBackend GetEffectiveBackend();

    /// <summary>
    /// Abandons <paramref name="failed"/> for the rest of the process and resolves the next backend,
    /// releasing the sessions built on it. Returns <paramref name="failed"/> itself when there is
    /// nothing left to fall back to or the provider had already been abandoned, so a caller can tell
    /// whether a retry on another provider is worth attempting.
    /// <para>
    /// This exists for a provider that attaches cleanly, passes the model probe at 256 px, and then
    /// cannot run the same models on a real page: every candidate then fails structurally, which is
    /// otherwise a permanently failed chapter (the verdicts are recorded per device fingerprint, so a
    /// retry in a later process lands on the same provider and the same verdicts). The demotion is
    /// once per process — nothing here re-enters — and the caller has to drop the model verdicts it
    /// recorded on the abandoned provider, because those say nothing about the next one.
    /// </para>
    /// </summary>
    Shared.Configuration.GpuBackend DemoteBackend(Shared.Configuration.GpuBackend failed) =>
        GetEffectiveBackend();

    /// <summary>
    /// Enters a scoped execution block during which active model sessions cannot be disposed by
    /// eviction or session invalidation. Multiple inference scopes may run concurrently.
    /// </summary>
    IDisposable EnterInferenceScope() => NullInferenceScope.Instance;

    /// <summary>
    /// Acquires a session under a lease: enters the inference scope, fetches (or builds) the
    /// session from the default namespace (<paramref name="variant"/> null) or the upscale
    /// namespace, and protects the entry from eviction for as long as the lease is held.
    /// Disposing the lease ends the scope and releases the protection; disposal is idempotent.
    /// <para>
    /// The default implementation enters a scope via <see cref="EnterInferenceScope"/>, delegates
    /// to <see cref="GetOrCreateSession(string, string)"/> and reports
    /// <see cref="SessionLease.Created"/> false, so test doubles keep working unchanged.
    /// </para>
    /// </summary>
    SessionLease AcquireSession(string modelPath, string? variant = null)
    {
        IDisposable scope = EnterInferenceScope();
        try
        {
            // A null variant is the default namespace's key, which the one-argument overload is.
            return new SessionLease(
                variant is null
                    ? GetOrCreateSession(modelPath)
                    : GetOrCreateSession(modelPath, variant),
                created: false,
                scope.Dispose
            );
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The number of sessions the upscale namespace keeps resident, given
    /// <see cref="Shared.Configuration.UpscalerConfig.MaxCachedSessions"/> and the resolved
    /// backend: automatic (0) is
    /// 3 on CUDA and 1 everywhere else, an explicit value is honoured on CUDA and clamped to 1
    /// elsewhere. The engine reads it to decide whether multi-shape caching is active — above 1,
    /// sessions for different shapes stay resident instead of the cache being flushed on every
    /// shape change.
    /// <para>
    /// The default implementation reports 1 (the single-session behaviour), so test doubles and
    /// alternative factories keep the engine's existing path.
    /// </para>
    /// </summary>
    int GetEffectiveSessionCapacity() => 1;

    /// <summary>
    /// The (model full path, variant) keys currently resident in the upscale namespace, in no
    /// particular order. The engine discounts its budget fallback against the predicted footprint
    /// of every resident session, so it needs to know which variants the cache still holds — and
    /// which model each belongs to: the same variant string can be resident for two models, and
    /// the engine accounts for their figures separately and prunes them separately.
    /// <para>
    /// The default implementation reports nothing, which the engine reads as "no variant is
    /// resident": its per-variant figures are then dropped and the fallback discount falls back
    /// to the last grid's figures, as it did before multi-session caching existed.
    /// </para>
    /// </summary>
    IReadOnlyList<(string ModelPath, string Variant)> GetResidentUpscaleSessionVariants() => [];

    /// <summary>
    /// Monotonic generation of the hint state. It starts at zero and is incremented by
    /// <see cref="ClearUpscaleSessionHints"/>, by every cache flush or invalidation
    /// (<see cref="InvalidateSession"/>, <see cref="InvalidateAllSessions"/>,
    /// <see cref="ReleaseCachedSessions"/>, a backend demotion and factory disposal) and when the
    /// effective upscale capacity changes. An ordinary <see cref="SetUpscaleSessionHints"/>
    /// refresh does not bump it. A preload snapshots it and discards its result if it moved while
    /// the session was being built.
    /// <para>
    /// The default implementation reports 0, so test doubles need not implement hinting.
    /// </para>
    /// </summary>
    long UpscaleSessionHintEpoch => 0;

    /// <summary>
    /// Replaces the ordered list of upcoming upscale-namespace uses. Each hint names a model path
    /// and variant and a distance where lower is sooner (<c>0</c> is the next/current use).
    /// Duplicate keys collapse to the minimum distance; empty or unknown model paths are ignored.
    /// Hints are advisory and only influence eviction and optional preloading, never which
    /// session a caller gets.
    /// <para>
    /// The default implementation ignores them, which leaves test doubles and alternative
    /// factories on their existing behaviour.
    /// </para>
    /// </summary>
    void SetUpscaleSessionHints(IReadOnlyList<SessionUseHint> hints) { }

    /// <summary>
    /// Drops every upcoming-use hint and bumps <see cref="UpscaleSessionHintEpoch"/>. Any preload
    /// in progress is told to cancel and its result will be discarded if it finishes anyway.
    /// <para>
    /// The default implementation does nothing; the epoch stays 0.
    /// </para>
    /// </summary>
    void ClearUpscaleSessionHints() { }

    /// <summary>
    /// Optionally builds and caches an idle upscale-namespace session for an upcoming use, outside
    /// the inference path. Synchronous and best-effort: it returns true only when it created and
    /// inserted a new idle session, and false when it was skipped, disabled, already resident,
    /// cancelled, raced a foreground acquisition, or failed. The key does not have to appear in
    /// the current hint list; hints protect resident idle sessions from being evicted for a
    /// preload and invalidate a preload whose hinted key is removed while it is being built. A
    /// preload failure never propagates
    /// (a session that cannot be created now will be reported by the foreground caller that
    /// needs it). Disposal of the ONNX session itself is not abortable mid-construction; the
    /// cancellation token is checked before and after the build and the result is discarded if
    /// the preload was invalidated.
    /// <para>
    /// The default implementation reports false, so test doubles and alternative factories keep
    /// their existing path.
    /// </para>
    /// </summary>
    bool TryPreloadUpscaleSession(
        string modelPath,
        string variant,
        CancellationToken cancellationToken = default
    ) => false;

    private sealed class NullInferenceScope : IDisposable
    {
        public static readonly NullInferenceScope Instance = new();

        public void Dispose() { }
    }
}
