using Microsoft.ML.OnnxRuntime;

namespace MangaIngestWithUpscaling.Shared.Services.Inference;

/// <summary>
/// Creates and caches <see cref="InferenceSession"/> instances configured with optimal
/// execution providers (CUDA for NVIDIA, WebGPU for AMD/Intel/macOS/Windows, DirectML on Windows, or CPU fallback).
/// </summary>
public interface IOnnxSessionFactory : IDisposable
{
    /// <summary>
    /// Gets a cached session for the specified model path, or creates and caches a new one if not present.
    /// </summary>
    InferenceSession GetOrCreateSession(string modelPath);

    /// <summary>
    /// Creates a new un-cached <see cref="InferenceSession"/> for the specified model path.
    /// </summary>
    InferenceSession CreateSession(string modelPath);

    /// <summary>
    /// Invalidates and disposes the cached session for the specified model path if present.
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
    /// memory is actually free for the caller's next step.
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
    /// eviction or session invalidation.
    /// <para>
    /// Multiple inference scopes may run concurrently, and on every provider but WebGPU they do: the
    /// scope is a lifetime barrier, not an execution one. On WebGPU, <em>execution</em> is
    /// additionally serialised by <see cref="EnterRunGate"/> inside each scope, because upstream
    /// onnxruntime #32561 makes concurrent <c>Session.Run</c> calls across sessions segfault on
    /// Linux/Vulkan — a SIGSEGV cannot be caught or retried. The scopes themselves remain concurrent
    /// for lifetime purposes on that provider too.
    /// </para>
    /// </summary>
    IDisposable EnterInferenceScope() => NullInferenceScope.Instance;

    /// <summary>
    /// Acquires the per-factory execution gate that must be held around a <c>Session.Run</c> call.
    /// <para>
    /// Once the WebGPU execution provider has been attached to a session this serialises <c>Run</c>
    /// across every session the factory hands out, because the WebGPU EP segfaults (Linux/Vulkan) when
    /// two sessions run concurrently (upstream onnxruntime #32561), and such a fault kills the process
    /// rather than surfacing as an exception. The trigger is the attach event, not the current
    /// resolution: <see cref="GetEffectiveBackend"/> re-resolves a provisional resolution and can move
    /// away from WebGPU without releasing the sessions built on it, so the gate must stay engaged for
    /// as long as those sessions can run. A process that never attaches WebGPU gets a no-op lease, so
    /// CUDA/CPU/DirectML/OpenVINO/MIGraphX pay nothing for it.
    /// </para>
    /// <para>
    /// Must be acquired <em>after</em> <see cref="EnterInferenceScope"/> and released <em>before</em> it.
    /// The write lock that retirement, <see cref="ReleaseCachedSessions"/> and disposal take does
    /// <em>not</em> wait for the gate, so a gate held outside a scope would let those free a session a
    /// <c>Run</c> is still executing — a use-after-free. Inside the scope, the gate holder is counted by
    /// the read lock and the free waits for it; with this order every acquisition path is scope → gate
    /// and the write lock is only ever taken by callers holding neither.
    /// </para>
    /// <para>
    /// The wait is bounded by <paramref name="cancellationToken"/>; cancellation throws
    /// <see cref="OperationCanceledException"/> so a page waiting behind a wedged provider fails and the
    /// queue moves on rather than freezing. <paramref name="seam"/> names the caller in the slow-wait
    /// diagnostic only.
    /// </para>
    /// </summary>
    IDisposable? EnterRunGate(CancellationToken cancellationToken, string seam) =>
        WebGpuRunGateRegistry.For(this).Enter(cancellationToken, seam);

    private sealed class NullInferenceScope : IDisposable
    {
        public static readonly NullInferenceScope Instance = new();

        public void Dispose() { }
    }
}
