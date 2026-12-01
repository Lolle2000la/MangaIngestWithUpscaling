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
/// and the detector's <c>SplitDetectionService.RunImplOverride</c> — do not execute concurrently when the
/// factory's effective backend is WebGPU. Upstream onnxruntime #32561 segfaults the WebGPU EP when two
/// sessions <c>Run</c> at once, and a SIGSEGV cannot be caught or retried, so this is a process kill
/// waiting to happen whenever the detector and the upscaler overlap (they are independent hosted
/// services running under separate read scopes, which do not serialise).
/// <para>
/// The harness is CPU-only: it never needs a GPU, because the factory is a stub that just reports the
/// backend and the seam overrides replace the actual inference. What is measured is the gate the seams
/// take, which is exactly the production behaviour on WebGPU.
/// </para>
/// </summary>
public sealed class WebGpuRunGateTests : IDisposable
{
    private const int HoldMilliseconds = 1000;

    private readonly string _dir = Directory.CreateTempSubdirectory("webgpu_run_gate").FullName;
    private readonly ConcurrencyProbe _probe = new(HoldMilliseconds);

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
    public async Task ConcurrentUpscaleAndDetection_OnWebGpu_NeverRunAtTheSameTime()
    {
        // The regression: a read scope only guards a session's lifetime, so on WebGPU the detector and
        // the upscaler can both be inside Session.Run at once — and the second one segfaults the
        // process. With the gate the two seam calls are serialised and the peak concurrency is 1.
        int maxConcurrency = await RunBothSeamsConcurrently(GpuBackend.WebGPU);

        Assert.Equal(1, maxConcurrency);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConcurrentUpscaleAndDetection_OnCuda_StillRunsInParallel()
    {
        // The negative control: the gate is WebGPU-only. If the harness could not observe >1 here it
        // would prove nothing about the test above (it might be measuring a harness that never overlaps
        // at all), and a change that serialised every backend would silently halve a CUDA worker's
        // throughput. Both seams must reach concurrency 2.
        int maxConcurrency = await RunBothSeamsConcurrently(GpuBackend.CUDA);

        Assert.True(
            maxConcurrency >= 2,
            $"CUDA runs were serialised (peak concurrency {maxConcurrency}); the WebGPU gate is not backend-scoped"
        );
    }

    private async Task<int> RunBothSeamsConcurrently(GpuBackend backend)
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
        var factory = new ReportingSessionFactory(backend, detectorSession);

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

        // Both overrides hold the seam for a fixed window, counting how many are inside it at once.
        // They run inside the gate the seam takes, so on WebGPU only one can hold at a time.
        OnnxTiler.RunImplOverride.Value = (session, input) =>
        {
            _probe.EnterAndHold();
            return session.Run([input]);
        };
        SplitDetectionService.RunImplOverride.Value = (session, inputs, outputNames, runOptions) =>
        {
            _probe.EnterAndHold();
            return session.Run(inputs, outputNames, runOptions);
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
                    cancellationToken: token,
                    sessionFactory: factory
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

        return _probe.MaxConcurrency;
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
    /// Reports the backend the test wants and hands out one pre-built session; the seams never fetch
    /// it for the upscaler (the test passes that session directly), and the detector gets the one it
    /// was built with. <see cref="IOnnxSessionFactory.EnterRunGate"/> is the interface default, so this
    /// stub exercises the same gate logic production does.
    /// </summary>
    private sealed class ReportingSessionFactory(GpuBackend backend, InferenceSession session)
        : IOnnxSessionFactory
    {
        public GpuBackend GetEffectiveBackend() => backend;

        public InferenceSession GetOrCreateSession(string modelPath) => session;

        public InferenceSession CreateSession(string modelPath) => session;

        public void InvalidateSession(string modelPath) { }

        public void InvalidateAllSessions() { }

        public void Dispose() { }
    }

    /// <summary>
    /// Counts the seam calls that are inside their hold window at the same time and remembers the
    /// peak, so an overlap of two is distinguishable from two serial calls.
    /// </summary>
    private sealed class ConcurrencyProbe(int holdMilliseconds)
    {
        private int _active;
        private int _maxConcurrency;

        public int MaxConcurrency => Volatile.Read(ref _maxConcurrency);

        public void EnterAndHold()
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

            Thread.Sleep(holdMilliseconds);
            Interlocked.Decrement(ref _active);
        }
    }
}
