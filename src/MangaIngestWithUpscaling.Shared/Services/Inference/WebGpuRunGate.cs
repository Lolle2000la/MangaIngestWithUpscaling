using System.Runtime.CompilerServices;
using MangaIngestWithUpscaling.Shared.Configuration;

namespace MangaIngestWithUpscaling.Shared.Services.Inference;

/// <summary>
/// Serialises <c>InferenceSession.Run</c> calls issued through one <see cref="IOnnxSessionFactory"/>,
/// but only for the WebGPU execution provider.
/// <para>
/// Upstream onnxruntime #32561: the WebGPU EP segfaults (Linux/Vulkan) when <c>Run</c> executes
/// concurrently across two sessions. The app reaches that shape — the split detector and the upscaler
/// are independent hosted services and each runs under its own <see cref="IOnnxSessionFactory.EnterInferenceScope"/>
/// read scope, and a read/read pair does not serialise — and a SIGSEGV cannot be caught or retried, it
/// kills the process. Every other provider runs concurrent sessions safely, so this is a no-op for them.
/// </para>
/// <para>
/// The gate is taken <em>after</em> the inference scope and released <em>before</em> it, by the call
/// sites that wrap the <c>Run</c> seam. That ordering is load-bearing: retirement/drain takes the
/// scope's write lock only from threads holding no scope, so the only lock order is read scope → gate
/// and no cycle can form.
/// </para>
/// </summary>
internal sealed class WebGpuRunGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Whether delivery should be serialised. Once the process has run on WebGPU it stays set: the
    /// effective backend can change underneath a caller (<see cref="IOnnxSessionFactory.DemoteBackend"/>),
    /// and a run already in flight on a WebGPU session during that transition would otherwise race the
    /// next page. Engaged fail-safe on such transitions, and it never engages on a process that has
    /// only ever run CUDA/CPU/other providers, so those pay nothing.
    /// </summary>
    private volatile bool _serialise;

    public IDisposable Enter(GpuBackend backend)
    {
        if (backend == GpuBackend.WebGPU)
        {
            _serialise = true;
        }

        if (!_serialise)
        {
            return NoLease.Instance;
        }

        _gate.Wait();
        return new Lease(_gate);
    }

    private sealed class NoLease : IDisposable
    {
        public static readonly NoLease Instance = new();

        public void Dispose() { }
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}

/// <summary>
/// Holds one <see cref="WebGpuRunGate"/> per factory, so the gate's state belongs to the factory the
/// scopes do (<see cref="OnnxSessionFactory"/> is a singleton, so in production that is one gate for the
/// process) without putting mutable state in the default interface method's declaring assembly.
/// </summary>
internal static class WebGpuRunGateRegistry
{
    private static readonly ConditionalWeakTable<IOnnxSessionFactory, WebGpuRunGate> Gates = new();

    public static WebGpuRunGate For(IOnnxSessionFactory factory) =>
        Gates.GetValue(factory, static _ => new WebGpuRunGate());
}
