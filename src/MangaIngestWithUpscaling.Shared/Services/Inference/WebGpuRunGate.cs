using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Services.Inference;

/// <summary>
/// Serialises <c>InferenceSession.Run</c> calls issued through one <see cref="IOnnxSessionFactory"/>,
/// but only once the WebGPU execution provider has actually been attached to a session.
/// <para>
/// Upstream onnxruntime #32561: the WebGPU EP segfaults (Linux/Vulkan) when <c>Run</c> executes
/// concurrently across two sessions. The app reaches that shape — the split detector and the upscaler
/// are independent hosted services and each runs under its own <see cref="IOnnxSessionFactory.EnterInferenceScope"/>
/// read scope, and a read/read pair does not serialise — and a SIGSEGV cannot be caught or retried, it
/// kills the process. Every other provider runs concurrent sessions safely, so this is a no-op for them.
/// </para>
/// <para>
/// The trigger is the attach event, not the current resolution. <see cref="IOnnxSessionFactory.GetEffectiveBackend"/>
/// re-resolves a provisional resolution on an interval (a transient probe failure leaves the WebGPU-at-boot
/// resolution provisional on Linux), and a re-resolution can move <em>away</em> from WebGPU without
/// releasing the sessions already built on it. Reading the current backend at lease time would therefore
/// hand out ungated leases while a WebGPU session is still alive. Marking on attach makes the flag
/// fail-safe by construction and takes provider resolution off the per-tile hot path.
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
    /// <summary>How long a waiter blocks before it logs that the gate is still held.</summary>
    private static readonly TimeSpan SlowWaitWarning = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Whether delivery should be serialised. Set the first time the WebGPU EP is attached to a session
    /// and never cleared: the sessions built on WebGPU outlive a provisional re-resolution that moves the
    /// backend, so gating must outlive it too. A process that never attaches WebGPU never sets it and
    /// pays nothing for it.
    /// </summary>
    private volatile bool _webGpuAttached;

    /// <summary>
    /// The seam that last acquired the gate, for the slow-wait warning. Read only by a waiter that has
    /// already been blocked past <see cref="SlowWaitWarning"/>, so a stale value is at worst a stale name
    /// in a diagnostic line.
    /// </summary>
    private string _holderSeam = "unknown";

    private ILogger? _logger;

    /// <summary>
    /// Records that a session was built with the WebGPU EP. Called from the factory's provider-attach
    /// success path, so the flag describes sessions that exist rather than the resolution that happens to
    /// be cached at lease time.
    /// </summary>
    public void MarkWebGpuAttached(ILogger? logger)
    {
        _logger = logger;
        _webGpuAttached = true;
    }

    /// <summary>
    /// Acquires the gate, or returns <see langword="null"/> when no WebGPU session has ever been built
    /// (the common non-WebGPU case).
    /// <para>
    /// The wait is bounded by <paramref name="cancellationToken"/>, never by a wall-clock timeout that
    /// would abort a healthy long inference: a native <c>Run</c> wedged inside a driver cannot be aborted
    /// from managed code (see <c>RunOptions.Terminate</c>), so the only safe bound is the page's own token.
    /// A waiter that has been blocked past <see cref="SlowWaitWarning"/> logs which seam is holding the
    /// gate and keeps waiting; when the page is cancelled the wait throws
    /// <see cref="OperationCanceledException"/>, so the page fails and the queue moves on instead of
    /// parking forever.
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">The page's token; cancellation aborts the wait.</param>
    /// <param name="seam">The seam acquiring the gate, named only in the slow-wait warning.</param>
    public IDisposable? Enter(CancellationToken cancellationToken, string seam)
    {
        if (!_webGpuAttached)
        {
            return null;
        }

        while (!_gate.Wait(SlowWaitWarning, cancellationToken))
        {
            _logger?.LogWarning(
                "The WebGPU inference gate has been held by the {Holder} seam for over {Seconds} s; the {Waiting} seam is still waiting. A native Run may be wedged in a driver kernel that cannot be aborted from managed code, in which case later pages fail only when their own cancellation token fires.",
                Volatile.Read(ref _holderSeam),
                SlowWaitWarning.TotalSeconds,
                seam
            );
        }

        _holderSeam = seam;
        return new Lease(_gate);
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
