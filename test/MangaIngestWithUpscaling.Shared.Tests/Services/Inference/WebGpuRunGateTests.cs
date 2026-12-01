using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using NetVips;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Inference;

/// <summary>
/// Pins that the two production <c>Session.Run</c> seams — the tiler's <see cref="OnnxTiler.RunImplOverride"/>
/// and the detector's <c>SplitDetectionService.RunImplOverride</c> — do not execute concurrently once the
/// WebGPU execution provider has been attached. Upstream onnxruntime #32561 segfaults the WebGPU EP when
/// two sessions <c>Run</c> at once, and a SIGSEGV cannot be caught or retried, so this is a process kill
/// waiting to happen wherever the detector and the upscaler overlap (they are independent hosted services
/// running under separate read scopes, which do not serialise).
/// <para>
/// The harness is CPU-only: it never needs a GPU, because the factory is a stub and the seam overrides
/// replace the actual inference. What is measured is the gate the seams take, which is the production
/// behaviour on WebGPU.
/// </para>
/// <para>
/// <b>What this suite does not prove.</b> The production trigger — the mark in
/// <see cref="OnnxSessionFactory.CreateSession"/> that fires once a real WebGPU session has been
/// constructed — is exercised here only through a test double that calls
/// <see cref="WebGpuRunGateRegistry"/> directly, not through the real attach path, which needs a WebGPU
/// device this CPU-only suite does not have. That one line is therefore verified by inspection
/// (it is the only WebGPU <c>AppendExecutionProvider</c> call site in <c>src/</c>, and the mark sits
/// after the session is constructed so the CPU fallback cannot set it), not by a test. A regression
/// there — deleting the mark, or moving it back onto the probe path — would leave all three tests
/// green: they would merely be gating a double that still marks itself.
/// </para>
/// </summary>
public sealed class WebGpuRunGateTests : IDisposable
{
    /// <summary>
    /// How long a seam waits for the other to reach the rendezvous. A gated seam never arrives (that is
    /// the point of the gate), so the first waiter times out and proceeds; an ungated one arrives well
    /// inside this bound.
    /// </summary>
    private static readonly TimeSpan RendezvousTimeout = TimeSpan.FromSeconds(5);

    private readonly string _dir = Directory.CreateTempSubdirectory("webgpu_run_gate").FullName;

    public void Dispose()
    {
        OnnxTiler.RunImplOverride.Value = null!;
        SplitDetectionService.RunImplOverride.Value = null!;
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WhenWebGpuIsAttached_ConcurrentUpscaleAndDetection__NeverRunAtTheSameTime()
    {
        // The regression: a read scope only guards a session's lifetime, so on WebGPU the detector and
        // the upscaler can both be inside Session.Run at once — and the second one segfaults the
        // process. With the gate the two seam calls are serialised and peak concurrency is 1.
        var probe = new ConcurrencyProbe(RendezvousTimeout);

        int maxConcurrency = await RunBothSeams(
            GpuBackend.WebGPU,
            webGpuSessionCreated: true,
            probe
        );

        // Both seams must actually have run: a green that only measured one seam would prove nothing
        // about their interaction (and would also be what a detector that never reached its seam shows).
        Assert.Equal(1, probe.UpscaleCalls);
        Assert.Equal(1, probe.DetectorCalls);
        Assert.Equal(1, maxConcurrency);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WhenWebGpuIsNotAttached_ConcurrentUpscaleAndDetection__StillRunInParallel()
    {
        // The negative control: the gate is WebGPU-only. If the harness could not observe >1 here it
        // would prove nothing about the test above, and a change that serialised every backend would
        // silently halve a CUDA worker's throughput. The rendezvous latches both seams inside before
        // either leaves, so the overlap is established rather than hoped for.
        var probe = new ConcurrencyProbe(RendezvousTimeout);

        int maxConcurrency = await RunBothSeams(
            GpuBackend.CUDA,
            webGpuSessionCreated: false,
            probe
        );

        Assert.Equal(1, probe.UpscaleCalls);
        Assert.Equal(1, probe.DetectorCalls);
        Assert.True(
            maxConcurrency >= 2,
            $"CUDA runs were serialised (peak concurrency {maxConcurrency}); the WebGPU gate is not scoped to WebGPU"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AfterAProvisionalReresolutionMovesOffWebGpu_WebGpuSessionsStillSerialise()
    {
        // Finding: the trigger must be the attach event, not the current resolution. GetEffectiveBackend
        // re-resolves a provisional (WebGPU-at-boot) resolution on an interval; if the re-probe lands on
        // CUDA nothing releases the WebGPU sessions already built, so a lease that reads the *current*
        // backend would be ungated while a WebGPU session is still executing. Here a WebGPU session was
        // created, then the resolution flipped to CUDA before any seam ran: the two seams must still be
        // serialised.
        var probe = new ConcurrencyProbe(RendezvousTimeout);

        int maxConcurrency = await RunBothSeams(GpuBackend.CUDA, webGpuSessionCreated: true, probe);

        Assert.Equal(1, probe.UpscaleCalls);
        Assert.Equal(1, probe.DetectorCalls);
        Assert.Equal(1, maxConcurrency);
    }

    private async Task<int> RunBothSeams(
        GpuBackend reportedBackend,
        bool webGpuSessionCreated,
        ConcurrencyProbe probe
    )
    {
        CancellationToken token = TestContext.Current.CancellationToken;

        string detectorModel = TinyOnnxModel.WritePeakMaskDetector(
            Path.Combine(_dir, "models"),
            fileName: "page_break_detector.onnx"
        );
        string upscalerModel = TinyOnnxModel.WriteNearestUpscaler(
            Path.Combine(_dir, "models"),
            scale: 2,
            fp16: false,
            fileName: "upscaler.onnx"
        );
        string imagePath = WriteDecodableImage("page.png");

        using var detectorSession = new InferenceSession(detectorModel);
        using var upscalerSession = new InferenceSession(upscalerModel);
        var factory = new ReportingSessionFactory(
            reportedBackend,
            detectorSession,
            webGpuSessionCreated
        );

        var service = new SplitDetectionService(
            factory,
            NullLogger<SplitDetectionService>.Instance,
            Substitute.For<IStringLocalizer<SplitDetectionService>>(),
            Options.Create(
                new UpscalerConfig
                {
                    ModelsDirectory = Path.Combine(_dir, "models"),
                    MemoryBudgetBytes = "4GiB",
                }
            )
        );

        // Both overrides latch with the peer and count how many are inside at once. They run inside
        // the gate the seam takes, so on WebGPU only one can be inside at a time.
        OnnxTiler.RunImplOverride.Value = (session, input) =>
        {
            probe.BeginUpscale(token);
            try
            {
                return session.Run([input]);
            }
            finally
            {
                probe.End();
            }
        };
        SplitDetectionService.RunImplOverride.Value = (session, inputs, outputNames, runOptions) =>
        {
            probe.BeginDetector(token);
            try
            {
                return session.Run(inputs, outputNames, runOptions);
            }
            finally
            {
                probe.End();
            }
        };

        const int size = 32;
        const int scale = 2;
        byte[] rgb = new byte[size * size * 3];
        OnnxTiler.TileSplit split = OnnxTiler.TileSplit.For(size, size, 128);

        // A long-running task gets a dedicated thread, so neither caller can be starved by the pool
        // before it reaches its seam; the reset event starts both at the same instant.
        using var start = new ManualResetEventSlim(false);
        Task upscale = Task.Factory.StartNew(
            () =>
            {
                start.Wait(token);
                OnnxTiler.UpscaleRgb(
                    rgb,
                    size,
                    size,
                    scale,
                    upscalerSession,
                    split,
                    factory,
                    cancellationToken: token
                );
            },
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        Task detect = Task
            .Factory.StartNew(
                async () =>
                {
                    start.Wait(token);
                    await service.DetectSplitsAsync(imagePath, cancellationToken: token);
                },
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            )
            .Unwrap();

        start.Set();
        await Task.WhenAll(upscale, detect);

        return probe.MaxConcurrency;
    }

    private string WriteDecodableImage(string fileName)
    {
        // 768 px wide, so the detector's fixed-width resize is a no-op; short, so it is a single
        // detector window (one seam call, matching the tiler's single tile).
        const int width = 768;
        const int height = 4;
        var pixels = new byte[width * height * 3];
        Array.Fill(pixels, (byte)128);

        string path = Path.Combine(_dir, fileName);
        using var image = Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
        image.WriteToFile(path);
        return path;
    }

    /// <summary>
    /// Reports the backend the test wants, hands out one pre-built session, and — when
    /// <c>webGpuSessionCreated</c> is set — marks this factory's gate as having attached WebGPU, exactly
    /// as <see cref="OnnxSessionFactory"/>'s provider-attach path does when it builds a WebGPU session.
    /// The reported backend and the attach mark are independent so a test can model the provisional
    /// re-resolution that moves the backend away from WebGPU while the WebGPU session still exists.
    /// </summary>
    private sealed class ReportingSessionFactory : IOnnxSessionFactory
    {
        private readonly GpuBackend _backend;
        private readonly InferenceSession _session;

        public ReportingSessionFactory(
            GpuBackend backend,
            InferenceSession session,
            bool webGpuSessionCreated
        )
        {
            _backend = backend;
            _session = session;
            if (webGpuSessionCreated)
            {
                WebGpuRunGateRegistry.For(this).MarkWebGpuAttached(null);
            }
        }

        public GpuBackend GetEffectiveBackend() => _backend;

        public InferenceSession GetOrCreateSession(string modelPath) => _session;

        public InferenceSession CreateSession(string modelPath) => _session;

        public void InvalidateSession(string modelPath) { }

        public void InvalidateAllSessions() { }

        public void Dispose() { }
    }

    /// <summary>
    /// Counts the seam calls that are inside their window at the same time and remembers the peak, so
    /// an overlap of two is distinguishable from two serial calls. Each seam call also latches on a
    /// two-party <see cref="CountdownEvent"/> before running: an ungated peer arrives and releases the
    /// latch while the first is still inside (so the overlap is established, not a wall-clock race),
    /// while a gated peer cannot arrive and the first waits out <see cref="RendezvousTimeout"/>.
    /// </summary>
    private sealed class ConcurrencyProbe(TimeSpan rendezvousTimeout)
    {
        private readonly CountdownEvent _rendezvous = new(2);
        private int _active;
        private int _maxConcurrency;
        private int _upscaleCalls;
        private int _detectorCalls;

        public int MaxConcurrency => Volatile.Read(ref _maxConcurrency);

        public int UpscaleCalls => Volatile.Read(ref _upscaleCalls);

        public int DetectorCalls => Volatile.Read(ref _detectorCalls);

        public void BeginUpscale(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _upscaleCalls);
            Begin(cancellationToken);
        }

        public void BeginDetector(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _detectorCalls);
            Begin(cancellationToken);
        }

        public void End() => Interlocked.Decrement(ref _active);

        private void Begin(CancellationToken cancellationToken)
        {
            int active = Interlocked.Increment(ref _active);
            int observed;
            do
            {
                observed = Volatile.Read(ref _maxConcurrency);
                if (active <= observed)
                {
                    break;
                }
            } while (
                Interlocked.CompareExchange(ref _maxConcurrency, active, observed) != observed
            );

            _rendezvous.Signal();
            _rendezvous.Wait(rendezvousTimeout, cancellationToken);
        }
    }
}
