using System.Text;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.AvifGpu;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using NetVips;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
/// The engine's GPU-AVIF behaviour with the avifgpu seam injected: the pre-encoded write, the encode
/// settings the page resolves to, the whole-page CPU retry on a setup failure, the descent on
/// out-of-memory, the sticky disable on a CUDA fault, the budget reservation and the one-shot
/// fallback warning. No GPU and no native library: the factory hands out real tiny-model sessions and
/// the CPU tiler runs for real wherever the page leaves the GPU path.
/// </summary>
public class OnnxUpscaleEngineAvifGpuTests : IDisposable
{
    private const int Width = 256;
    private const int Height = 288;
    private const int Scale = 2;

    /// <summary>
    /// A budget big enough that a 256x288 page plans a single tile — the grid the OOM descent halves
    /// — and independent of whatever device this host has.
    /// </summary>
    private const long FixedBudget = 8L * 1024 * 1024 * 1024;

    /// <summary>Bytes the fake GPU encoder "produces"; deliberately not a valid AVIF.</summary>
    private static readonly byte[] FakeAvifBytes = Encoding.UTF8.GetBytes("GPU-AVIF-PAGE");

    private readonly string _tempDir;
    private readonly string _modelPath;

    public OnnxUpscaleEngineAvifGpuTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"onnx_engine_avifgpu_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, Scale);
    }

    public void Dispose()
    {
        // The probe override is an AsyncLocal: clear it so a test that set it cannot leak into the
        // tests running beside it.
        AvifGpuNative.BackendOverride.Value = null;
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PreEncodedGpuBytesAreWrittenDirectlyWithoutNetVips()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        FakeSessionFactory factory = new();
        RecordingLogger logger = new();
        GpuSeamEngine engine = CreateEngine(factory, logger);

        string outputPath = Path.Combine(_tempDir, "pre_encoded.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 73,
            TestContext.Current.CancellationToken
        );

        // The file is the encoder's bytes themselves. A NetVips re-encode would produce different
        // bytes (and these are not even a valid AVIF), so the exact match is the proof that the
        // staged writer copied instead of encoding.
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Equal(
            new AvifGpuEncodeOptions(73, Mono: false, Yuv444: true),
            Assert.Single(engine.EncodeOptions)
        );
        // The page's encode stats are logged once, on the page that produced them.
        Assert.Contains(logger.Debugs, d =>
            d.Contains("GPU AVIF encode", StringComparison.Ordinal)
        );
        Assert.Equal(0, factory.InvalidateCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EncodeOptionsFollowThePageAndTheConfiguration()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);

        // A grayscale page is encoded mono whatever the chroma says, and an unset quality falls to
        // the NetVips writer's default of 80.
        GpuSeamEngine grayEngine = CreateEngine(new FakeSessionFactory());
        await grayEngine.UpscaleFileAsync(
            CreateGrayscalePng(),
            Path.Combine(_tempDir, "gray.avif"),
            Scale,
            CompressionFormat.Avif,
            quality: null,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(
            new AvifGpuEncodeOptions(80, Mono: true, Yuv444: true),
            Assert.Single(grayEngine.EncodeOptions)
        );

        // A colour page with Yuv420 configured is 4:2:0, and the configured quality is honoured.
        GpuSeamEngine yuv420Engine = CreateEngine(
            new FakeSessionFactory(),
            config: new UpscalerConfig
            {
                ModelsDirectory = _tempDir,
                UseCPU = true,
                AvifGpuChroma = AvifGpuChroma.Yuv420,
            }
        );
        await yuv420Engine.UpscaleFileAsync(
            CreateColorJpeg(),
            Path.Combine(_tempDir, "color.avif"),
            Scale,
            CompressionFormat.Avif,
            quality: 90,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(
            new AvifGpuEncodeOptions(90, Mono: false, Yuv444: false),
            Assert.Single(yuv420Engine.EncodeOptions)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GpuHandingRgbBackIsEncodedByNetVips()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        GpuSeamEngine engine = CreateEngine(new FakeSessionFactory());
        // The encode-failure fallback hands the page back as downloaded RGB (PreEncoded false); the
        // staged writer must encode it, not copy the buffer out as the file.
        engine.GpuResponse = _ => (NewRgb(Width * Scale, Height * Scale), false, default);

        string outputPath = Path.Combine(_tempDir, "rgb_fallback.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        using var outImg = Image.NewFromFile(outputPath);
        Assert.Equal(Width * Scale, outImg.Width);
        Assert.Equal(Height * Scale, outImg.Height);
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(0, engine.CpuTilerCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task NonFiniteEncodeFailsThePageAndInvalidatesTheSession()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        FakeSessionFactory factory = new();
        GpuSeamEngine engine = CreateEngine(factory);
        engine.GpuResponse = _ =>
            throw new NonFiniteModelOutputException("the accumulated page went NaN");

        string outputPath = Path.Combine(_tempDir, "nonfinite.avif");
        await Assert.ThrowsAsync<NonFiniteModelOutputException>(() =>
            engine.UpscaleFileAsync(
                CreateColorJpeg(),
                outputPath,
                Scale,
                CompressionFormat.Avif,
                quality: 80,
                TestContext.Current.CancellationToken
            )
        );

        // Non-finite pixels are the model's fault (the engine's existing NonFinite recovery must see
        // them): the session is invalidated and — with a single candidate — the page fails on the
        // retryable aggregate the ladder throws.
        Assert.False(File.Exists(outputPath), "a failed page must not be published");
        Assert.Equal(1, factory.InvalidateCalls);
        Assert.Equal(1, engine.GpuCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GpuOutOfMemoryJoinsTheDescentAndTheRetryStaysOnGpu()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        GpuSeamEngine engine = CreateEngine(new FakeSessionFactory());
        engine.GpuResponse = call =>
            call == 1
                ? throw new OutOfMemoryException("the accumulator did not fit")
                : (FakeAvifBytes, true, default);

        string outputPath = Path.Combine(_tempDir, "oom_descent.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        // The page was produced after the descent, and the retry stayed on the GPU path: an
        // out-of-memory is the memory-pressure descent's business, not a capability gap, so neither
        // the CPU tiler nor a NetVips downgrade may answer it. The planned grid for a 256x288 page
        // at the fixed budget is the whole page (1x1); the halved grid is 2x2 of 128x144.
        Assert.Equal(2, engine.GpuCalls);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Equal(new OnnxTiler.TileSplit(1, 1, Width, Height), engine.GpuSplits[0]);
        Assert.Equal(new OnnxTiler.TileSplit(2, 2, 128, 144), engine.GpuSplits[1]);
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetupFailureRetriesTheWholePageOnTheCpuTiler()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        FakeSessionFactory factory = new();
        GpuSeamEngine engine = CreateEngine(factory);
        engine.GpuResponse = _ =>
            throw new AvifGpuUnavailableException("no IO binding could be set up");

        string outputPath = Path.Combine(_tempDir, "setup_failure.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        // A setup failure is a capability gap, not a page failure: the whole page is retried on the
        // CPU tiler and written by NetVips, and neither the session nor the model is condemned.
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        using var outImg = Image.NewFromFile(outputPath);
        Assert.Equal(Width * Scale, outImg.Width);
        Assert.Equal(Height * Scale, outImg.Height);
        Assert.Equal(0, factory.InvalidateCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StickyCudaFaultDisablesTheGpuPathForLaterPages()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        FakeSessionFactory factory = new();
        GpuSeamEngine engine = CreateEngine(factory);
        engine.GpuResponse = _ =>
            throw new AvifGpuNativeException(AvifGpuStatus.Cuda, "the device is gone");

        string firstOutput = Path.Combine(_tempDir, "cuda_page1.avif");
        AvifGpuNativeException ex = await Assert.ThrowsAsync<AvifGpuNativeException>(() =>
            engine.UpscaleFileAsync(
                CreateColorJpeg(),
                firstOutput,
                Scale,
                CompressionFormat.Avif,
                quality: 80,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(AvifGpuStatus.Cuda, ex.Status);
        Assert.False(File.Exists(firstOutput), "a failed page must not be published");

        // The second page must not touch the GPU encoder again: the fault is sticky for the rest of
        // the process, and the page falls back to the CPU tiler with NetVips.
        string secondOutput = Path.Combine(_tempDir, "cuda_page2.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            secondOutput,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        using var outImg = Image.NewFromFile(secondOutput);
        Assert.Equal(Width * Scale, outImg.Width);

        // A CUDA fault from the encoder says nothing about the model: the session stays cached.
        Assert.Equal(0, factory.InvalidateCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task BudgetReservationAppliesOnlyWhenTheGpuPathIsActive()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);

        GpuSeamEngine avifEngine = CreateEngine(new FakeSessionFactory());
        await avifEngine.UpscaleFileAsync(
            CreateColorJpeg(),
            Path.Combine(_tempDir, "reserved.avif"),
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );
        // The tiny page's tiled and whole-page estimates both hit the 1280 MiB floor. The planner
        // asks for the tiled reservation, checks the whole-page reservation (same budget, so no
        // replan), and computes the final effective budget for the 1x1 grid: three calls.
        Assert.Equal(3, avifEngine.Reservations.Count);
        (
            long Budget,
            bool GpuActive,
            long OutputPixels,
            bool WholePage,
            long Result
        ) avifReservation = avifEngine.Reservations[0];
        Assert.True(avifReservation.GpuActive);
        Assert.Equal(FixedBudget, avifReservation.Budget);
        Assert.Equal(256L * 288 * 4, avifReservation.OutputPixels);
        Assert.False(avifReservation.WholePage);
        Assert.Equal(FixedBudget - AvifGpuSelection.GpuReservationBytes, avifReservation.Result);
        Assert.True(avifEngine.Reservations[1].WholePage);
        Assert.True(avifEngine.Reservations[2].WholePage);
        Assert.All(avifEngine.Reservations, call =>
            Assert.Equal(FixedBudget - AvifGpuSelection.GpuReservationBytes, call.Result)
        );

        // A page that never touches the GPU encoder must not have its budget reduced or reach the
        // reservation seam at all.
        GpuSeamEngine webpEngine = CreateEngine(new FakeSessionFactory());
        await webpEngine.UpscaleFileAsync(
            CreateColorJpeg(),
            Path.Combine(_tempDir, "reserved.webp"),
            Scale,
            CompressionFormat.Webp,
            quality: 80,
            TestContext.Current.CancellationToken
        );
        Assert.Empty(webpEngine.Reservations);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyGpuAvifReservationClampsAndNeverGoesNegative()
    {
        OnnxUpscaleEngine engine = new(
            Substitute.For<IOnnxSessionFactory>(),
            Options.Create(new UpscalerConfig()),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        // A budget smaller than the reservation: the whole of it goes, but the result never goes
        // negative — a page with a tiny explicit budget still plans something.
        Assert.Equal(0, engine.ApplyGpuAvifReservation(100, gpuActive: true, 0, wholePage: false));
        // A negative budget passes through untouched (the reservation clamps at zero).
        Assert.Equal(
            -50,
            engine.ApplyGpuAvifReservation(-50, gpuActive: true, 0, wholePage: false)
        );
        // An inactive page keeps its full budget.
        Assert.Equal(
            5000,
            engine.ApplyGpuAvifReservation(5000, gpuActive: false, 0, wholePage: false)
        );
        // Just over the small-page floor reservation: exactly the floor comes off.
        Assert.Equal(
            10,
            engine.ApplyGpuAvifReservation(
                AvifGpuSelection.GpuReservationBytes + 10,
                gpuActive: true,
                294_912,
                wholePage: false
            )
        );
        // A larger page reserves its size-aware tiled estimate, not the floor.
        long tiledEstimate = AvifGpuSelection.EstimateGpuAvifEncodeBytes(
            67_108_864,
            wholePage: false
        );
        Assert.True(tiledEstimate > AvifGpuSelection.GpuReservationBytes);
        Assert.Equal(
            10,
            engine.ApplyGpuAvifReservation(
                tiledEstimate + 10,
                gpuActive: true,
                67_108_864,
                wholePage: false
            )
        );
        // The whole-page estimate is larger than the tiled one at the same pixel count.
        long wholeEstimate = AvifGpuSelection.EstimateGpuAvifEncodeBytes(
            67_108_864,
            wholePage: true
        );
        Assert.True(wholeEstimate > tiledEstimate);
        Assert.Equal(
            10,
            engine.ApplyGpuAvifReservation(
                wholeEstimate + 10,
                gpuActive: true,
                67_108_864,
                wholePage: true
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ExplicitAv1GpuWarnsOnceWhenThePageCannotUseTheGpu()
    {
        // A CPU backend never qualifies, and an explicit Av1Gpu asks for the GPU encoder anyway: the
        // operator gets exactly one warning for the process, not one per page, and every page still
        // comes out on NetVips.
        RecordingLogger logger = new();
        GpuSeamEngine engine = CreateEngine(
            new FakeSessionFactory() { Backend = GpuBackend.CPU },
            logger,
            config: new UpscalerConfig
            {
                ModelsDirectory = _tempDir,
                UseCPU = true,
                AvifEncoder = AvifEncoder.Av1Gpu,
            }
        );

        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            Path.Combine(_tempDir, "warn1.avif"),
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            Path.Combine(_tempDir, "warn2.avif"),
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            1,
            logger.Warnings.Count(w =>
                w.Contains("GPU AVIF encoder was requested", StringComparison.Ordinal)
            )
        );
        Assert.Equal(0, engine.GpuCalls);
        Assert.Equal(2, engine.CpuTilerCalls);
        Assert.True(File.Exists(Path.Combine(_tempDir, "warn1.avif")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "warn2.avif")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AutoEncoderWithAnUnavailableProbeFallsBackSilently()
    {
        // The default (Auto) answers a capability gap with silence: the page simply comes out on
        // NetVips, with no warning to act on.
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: false);
        RecordingLogger logger = new();
        GpuSeamEngine engine = CreateEngine(new FakeSessionFactory(), logger);

        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            Path.Combine(_tempDir, "probe_fail.avif"),
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("GPU AVIF", StringComparison.Ordinal)
        );
        Assert.Equal(0, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        Assert.True(File.Exists(Path.Combine(_tempDir, "probe_fail.avif")));
    }

    private GpuSeamEngine CreateEngine(
        FakeSessionFactory factory,
        ILogger<OnnxUpscaleEngine>? logger = null,
        UpscalerConfig? config = null
    ) =>
        new(
            factory,
            Options.Create(
                config ?? new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
            ),
            Substitute.For<IDeviceMemoryCalibrator>(),
            logger ?? NullLogger<OnnxUpscaleEngine>.Instance
        );

    private string CreateColorJpeg()
    {
        byte[] rgb = new byte[Width * Height * 3];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * 3;
                rgb[i] = (byte)(x % 256);
                rgb[i + 1] = (byte)(y % 256);
                rgb[i + 2] = (byte)((x + y) % 256);
            }
        }

        using var image = Image.NewFromMemory(rgb, Width, Height, 3, Enums.BandFormat.Uchar);
        string path = Path.Combine(_tempDir, $"engine_avifgpu_{Guid.NewGuid():N}.jpg");
        image.WriteToFile(path, new VOption());
        return path;
    }

    private string CreateGrayscalePng()
    {
        byte[] rgb = new byte[Width * Height * 3];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            byte v = (byte)((i / 3) % 256);
            rgb[i] = v;
            rgb[i + 1] = v;
            rgb[i + 2] = v;
        }

        using var image = Image.NewFromMemory(rgb, Width, Height, 3, Enums.BandFormat.Uchar);
        // PNG, not JPEG: lossless, so the decoded channels stay exactly equal and IsGrayscale's
        // channel-divergence test cannot be swayed by compression noise.
        string path = Path.Combine(_tempDir, $"engine_avifgpu_gray_{Guid.NewGuid():N}.png");
        image.WriteToFile(path, new VOption());
        return path;
    }

    private static byte[] NewRgb(int width, int height)
    {
        byte[] rgb = new byte[width * height * 3];
        for (int i = 0; i < rgb.Length; i++)
        {
            rgb[i] = (byte)(i % 251);
        }

        return rgb;
    }

    /// <summary>
    /// Hands out real tiny-model sessions (the CPU tiler and the model probe run for real) and counts
    /// the invalidations and the synchronous flushes separately: an explicit <c>InvalidateSession</c>
    /// is the engine condemning the model, while a flush is the shape-change/descent plumbing and
    /// says nothing about fault.
    /// </summary>
    private sealed class FakeSessionFactory : IOnnxSessionFactory
    {
        private readonly Lock _lock = new();
        private InferenceSession? _session;

        public GpuBackend Backend { get; set; } = GpuBackend.CUDA;

        public int InvalidateCalls { get; private set; }

        public int ReleaseCalls { get; private set; }

        public InferenceSession GetOrCreateSession(string modelPath)
        {
            lock (_lock)
            {
                return _session ??= new InferenceSession(modelPath);
            }
        }

        public InferenceSession CreateSession(string modelPath) => new(modelPath);

        public void InvalidateSession(string modelPath)
        {
            lock (_lock)
            {
                InvalidateCalls++;
                _session?.Dispose();
                _session = null;
            }
        }

        public void InvalidateAllSessions()
        {
            lock (_lock)
            {
                _session?.Dispose();
                _session = null;
            }
        }

        public void ReleaseCachedSessions()
        {
            lock (_lock)
            {
                ReleaseCalls++;
            }

            InvalidateAllSessions();
        }

        public GpuBackend GetEffectiveBackend() => Backend;

        public void Dispose()
        {
            lock (_lock)
            {
                _session?.Dispose();
                _session = null;
            }
        }
    }

    /// <summary>
    /// An engine with every avifgpu-adjacent seam injected: the GPU encode itself (a recorded delegate
    /// that answers or throws per call), the CPU tiler call (counted, then run for real), the budget
    /// reservation (recorded, then the base rule applied) and the device figures (fixed, so the plan
    /// does not depend on the host's GPU).
    /// </summary>
    private sealed class GpuSeamEngine(
        IOnnxSessionFactory sessionFactory,
        IOptions<UpscalerConfig> config,
        IDeviceMemoryCalibrator calibrator,
        ILogger<OnnxUpscaleEngine> logger
    ) : OnnxUpscaleEngine(sessionFactory, config, calibrator, logger)
    {
        public List<AvifGpuEncodeOptions> EncodeOptions { get; } = [];

        public List<OnnxTiler.TileSplit> GpuSplits { get; } = [];

        public List<(
            long Budget,
            bool GpuActive,
            long OutputPixels,
            bool WholePage,
            long Result
        )> Reservations { get; } = [];

        public int GpuCalls { get; private set; }

        public int CpuTilerCalls { get; private set; }

        /// <summary>What the GPU seam does on call N (1-based); null answers a pre-encoded page.</summary>
        public Func<
            int,
            (byte[] Bytes, bool PreEncoded, AvifGpuStats Stats)
        >? GpuResponse { get; set; }

        protected internal override (
            byte[] Bytes,
            bool PreEncoded,
            AvifGpuStats Stats
        ) UpscaleViaTilerGpu(
            byte[] rgbBytes,
            int width,
            int height,
            int scale,
            InferenceSession session,
            OnnxTiler.TileSplit split,
            int deviceId,
            AvifGpuEncodeOptions encode,
            CancellationToken cancellationToken
        )
        {
            int call = ++GpuCalls;
            GpuSplits.Add(split);
            EncodeOptions.Add(encode);
            return GpuResponse is not null
                ? GpuResponse(call)
                : (FakeAvifBytes, true, new AvifGpuStats(12.5, 3.25, 4096, 7));
        }

        protected internal override byte[] UpscaleViaTiler(
            byte[] rgbBytes,
            int width,
            int height,
            int scale,
            InferenceSession session,
            OnnxTiler.TileSplit split,
            CancellationToken cancellationToken
        )
        {
            CpuTilerCalls++;
            return base.UpscaleViaTiler(
                rgbBytes,
                width,
                height,
                scale,
                session,
                split,
                cancellationToken
            );
        }

        protected internal override long ApplyGpuAvifReservation(
            long budget,
            bool gpuActive,
            long outputPixels,
            bool wholePage
        )
        {
            long result = base.ApplyGpuAvifReservation(budget, gpuActive, outputPixels, wholePage);
            Reservations.Add((budget, gpuActive, outputPixels, wholePage, result));
            return result;
        }

        protected internal override bool TryReadNvmlFreeBytes(int deviceId, out long freeBytes)
        {
            freeBytes = 64L * 1024 * 1024 * 1024;
            return true;
        }

        protected internal override long ReadAutoVramBudget(int deviceId, long ownSessionBytes) =>
            FixedBudget;

        protected internal override (long VramUsed, long GttUsed) ReadDeviceMemoryUsage(
            int deviceId
        ) => (0, 0);

        protected internal override long? ReadProcessMemoryBytes(int deviceId) => null;
    }

    /// <summary>A probe backend that answers one fixed verdict, for the eligibility gate only.</summary>
    private sealed class FakeProbeBackend(bool available) : IAvifGpuBackend
    {
        public AvifGpuProbeResult Probe(int deviceId) =>
            new(available, available ? null : "the fake probe said no");

        public IAvifGpuAccumulator CreateAccumulator(AvifGpuAccDescriptor descriptor) =>
            throw new InvalidOperationException(
                "the engine tests answer the GPU seam themselves; the accumulator is never reached"
            );
    }

    /// <summary>Captures warnings and debug lines so a test can assert what the engine decided.</summary>
    private sealed class RecordingLogger : ILogger<OnnxUpscaleEngine>
    {
        public List<string> Warnings { get; } = [];

        public List<string> Debugs { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            string message = formatter(state, exception);
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(message);
            }
            else if (logLevel == LogLevel.Debug)
            {
                Debugs.Add(message);
            }
        }
    }
}
