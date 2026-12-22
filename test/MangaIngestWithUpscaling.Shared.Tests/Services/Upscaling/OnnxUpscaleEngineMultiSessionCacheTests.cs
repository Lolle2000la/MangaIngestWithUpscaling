using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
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
/// The engine's behaviour when the session cache keeps more than one session
/// (<see cref="IOnnxSessionFactory.GetEffectiveSessionCapacity"/> above 1): a shape change adds a
/// variant-keyed cache entry instead of flushing the whole cache, a reused shape reuses the resident
/// session, only the page that built its shape measures it, and the out-of-memory descent still
/// releases everything regardless of the capacity.
/// <para>
/// The budget is pinned explicitly (<c>MemoryBudgetBytes</c>) and the device seams return zeros, so
/// the planned grid — and with it whether the descent can halve — does not depend on the host's real
/// device figures. On a host whose real budget plans a grid already at the halving floor the
/// descent cannot run at all, which is what makes the memory-retry tests host-dependent.
/// </para>
/// </summary>
public class OnnxUpscaleEngineMultiSessionCacheTests : IDisposable
{
    private const int Width = 256;
    private const int Height = 288;
    private const int WiderWidth = 512;
    private const int Scale = 2;

    private readonly string _tempDir;

    public OnnxUpscaleEngineMultiSessionCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"onnx_engine_multisession_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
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
    public async Task ShapeChange_WithCapacityAboveOne_AddsAVariantInsteadOfReleasingTheCache()
    {
        // The single-session path releases the whole cache on every shape change so the provider's
        // per-shape buffer cache cannot accumulate. Above capacity one that release is exactly what
        // must NOT happen: the new shape joins the cache under its own variant and the factory's LRU
        // decides what leaves. A regression to release-on-shape-change fails the release count.
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, Scale);
        var factory = new MultiSessionFactory(modelPath, capacity: 3);
        var engine = new SeamEngine(
            factory,
            Options.Create(
                new UpscalerConfig
                {
                    ModelsDirectory = _tempDir,
                    UseCPU = true,
                    MemoryBudgetBytes = "4GiB",
                }
            ),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        await RunPageAsync(engine, "1.webp", Width, Height);
        await RunPageAsync(engine, "2.webp", WiderWidth, Height);

        Assert.Equal(0, factory.ReleaseCalls);
        Assert.Equal(2, factory.Acquisitions.Count);
        Assert.All(factory.Acquisitions, a => Assert.True(a.Created));
        Assert.Equal(
            2,
            factory.Acquisitions.Select(a => a.Variant).Distinct(StringComparer.Ordinal).Count()
        );
        // Both grids stay resident next to each other: that is the point of the capacity.
        Assert.Equal(2, factory.VariantSessionCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SameShape_WithCapacityAboveOne_ReusesTheResidentSession()
    {
        // A/B/A across shapes is the factory's job; the engine's half is that a page whose variant
        // is already resident reports a reuse (Created false) and runs on the very same session
        // instance rather than building a second one for the same shape.
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, Scale);
        var factory = new MultiSessionFactory(modelPath, capacity: 3);
        var engine = new SeamEngine(
            factory,
            Options.Create(
                new UpscalerConfig
                {
                    ModelsDirectory = _tempDir,
                    UseCPU = true,
                    MemoryBudgetBytes = "4GiB",
                }
            ),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        await RunPageAsync(engine, "1.webp", Width, Height);
        await RunPageAsync(engine, "2.webp", Width, Height);

        Assert.Equal(0, factory.ReleaseCalls);
        Assert.Equal(2, factory.Acquisitions.Count);
        Assert.Equal(factory.Acquisitions[0].Variant, factory.Acquisitions[1].Variant);
        Assert.True(factory.Acquisitions[0].Created);
        Assert.False(factory.Acquisitions[1].Created);
        Assert.Same(factory.Acquisitions[0].Session, factory.Acquisitions[1].Session);
        Assert.Equal(1, factory.VariantSessionCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task OnlyThePageThatBuiltItsShape_MeasuresTheFootprint()
    {
        // The footprint measurement gates on the acquisition being fresh, which above capacity one
        // is the lease's Created flag: the page that built the shape allocates its buffers now and
        // measures them, the page that reused it allocates nothing and must record nothing (its
        // growth belongs to other tenants). Page 1 grows 500 -> 3000 MB across the page; page 2's
        // readings are deliberately flat-but-unchanged, because a reused page that recorded anyway
        // would size the next plan from noise.
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, Scale);
        var factory = new MultiSessionFactory(modelPath, capacity: 3);
        var calibrator = Substitute.For<IDeviceMemoryCalibrator>();
        var engine = new SeamEngine(
            factory,
            Options.Create(
                new UpscalerConfig
                {
                    ModelsDirectory = _tempDir,
                    UseCPU = true,
                    MemoryBudgetBytes = "4GiB",
                }
            ),
            calibrator,
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        // Page 1 builds its shape: outer start, model-page start, the gate re-read (the shape was
        // fresh), the recording, the outer after. Page 2 reuses: outer start, model-page start,
        // outer after — no gate re-read and no recording read.
        engine.ProcessReadings.Enqueue(500L * 1024 * 1024);
        engine.ProcessReadings.Enqueue(500L * 1024 * 1024);
        engine.ProcessReadings.Enqueue(500L * 1024 * 1024);
        engine.ProcessReadings.Enqueue(3000L * 1024 * 1024);
        engine.ProcessReadings.Enqueue(3000L * 1024 * 1024);
        engine.ProcessReadings.Enqueue(3000L * 1024 * 1024);
        engine.ProcessReadings.Enqueue(3000L * 1024 * 1024);
        engine.ProcessReadings.Enqueue(3000L * 1024 * 1024);

        await RunPageAsync(engine, "1.webp", Width, Height);
        await RunPageAsync(engine, "2.webp", Width, Height);

        OnnxTiler.TileSplit split = OnnxTiler.PlanTileSplit(
            Width,
            Height,
            Scale,
            modelPath,
            4L * 1024 * 1024 * 1024,
            new FileInfo(modelPath).Length,
            IsFp16(modelPath)
        );
        (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(split);
        // Exactly one recording across the two pages, with page 1's shape and page 1's growth:
        // a reused page that measured would record a second figure, and an argument-matching
        // Received(1) would not notice it.
        calibrator
            .Received(1)
            .RecordObservedTilePeak(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<long>()
            );
        calibrator
            .Received(1)
            .RecordObservedTilePeak(
                0,
                _tempDir,
                modelPath,
                Scale,
                paddedWidth,
                paddedHeight,
                2500L * 1024 * 1024
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task OomDescent_WithCapacityAboveOne_StillReleasesEveryResidentSession()
    {
        // The multi-session cache must not soften the out-of-memory backstop: the descent's flush
        // releases every resident session in every namespace, the halved retry builds fresh under
        // its own variant, and the page recovers. The pre-descent session has to be gone by the
        // end of the page — its arena is exactly what the OOM was about.
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, Scale);
        var factory = new MultiSessionFactory(modelPath, capacity: 3);
        var engine = new SeamEngine(
            factory,
            Options.Create(
                new UpscalerConfig
                {
                    ModelsDirectory = _tempDir,
                    UseCPU = true,
                    MemoryBudgetBytes = "4GiB",
                }
            ),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        )
        {
            TilerFault = new OutOfMemoryException("simulated pressure at the tiler call"),
            TilerFaultsLeft = 1,
        };

        string outputPath = Path.Combine(_tempDir, "descent.webp");
        await engine.UpscaleFileAsync(
            CreateTestJpeg(Width, Height),
            outputPath,
            Scale,
            CompressionFormat.Webp,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(1, engine.TilerFaultsThrown);
        Assert.True(File.Exists(outputPath));
        using var outImg = Image.NewFromFile(outputPath);
        Assert.Equal(Width * Scale, outImg.Width);
        Assert.Equal(Height * Scale, outImg.Height);

        // One flush — the descent's — and it disposed the session the OOM happened on; the halved
        // retry then built a fresh session under a second variant and is what stays resident.
        Assert.Equal(1, factory.ReleaseCalls);
        Assert.Equal(2, factory.Acquisitions.Count);
        Assert.All(factory.Acquisitions, a => Assert.True(a.Created));
        Assert.Contains(factory.Acquisitions[0].Session, factory.Disposed);
        Assert.DoesNotContain(factory.Acquisitions[1].Session, factory.Disposed);
        Assert.Equal(1, factory.VariantSessionCount);
    }

    private async Task RunPageAsync(
        OnnxUpscaleEngine engine,
        string outputName,
        int width,
        int height
    )
    {
        await engine.UpscaleFileAsync(
            CreateTestJpeg(width, height),
            Path.Combine(_tempDir, outputName),
            Scale,
            CompressionFormat.Webp,
            quality: 80,
            TestContext.Current.CancellationToken
        );
    }

    private string CreateTestJpeg(int width, int height)
    {
        byte[] rgb = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                rgb[i] = (byte)(x % 256);
                rgb[i + 1] = (byte)(y % 256);
                rgb[i + 2] = (byte)((x + y) % 256);
            }
        }

        using var image = Image.NewFromMemory(rgb, width, height, 3, Enums.BandFormat.Uchar);
        string path = Path.Combine(_tempDir, $"engine_multisession_{Guid.NewGuid():N}.jpg");
        image.WriteToFile(path, new VOption());
        return path;
    }

    private static bool IsFp16(string modelPath)
    {
        using var probe = new InferenceSession(modelPath);
        return probe.InputMetadata.TryGetValue("input", out var meta)
            && meta.ElementType == typeof(Float16);
    }

    /// <summary>
    /// A factory double with a variant dimension: sessions are keyed by variant (the engine's
    /// <see cref="SessionKey.ForUpscale"/> strings) and the one-argument path keeps a separate
    /// default-namespace entry, mirroring the real factory's split. Records every acquisition so
    /// the tests can pin which variant a page ran under and whether it was fresh.
    /// </summary>
    private sealed class MultiSessionFactory(string modelPath, int capacity) : IOnnxSessionFactory
    {
        private const string DefaultVariant = "__default__";
        private readonly Lock _lock = new();
        private readonly Dictionary<string, InferenceSession> _sessions = new(
            StringComparer.Ordinal
        );

        /// <summary>Every <see cref="AcquireSession"/> call, in order.</summary>
        public List<(
            string Variant,
            bool Created,
            InferenceSession Session
        )> Acquisitions { get; } = [];

        /// <summary>Every session this factory disposed, in order.</summary>
        public List<InferenceSession> Disposed { get; } = [];

        /// <summary>How often the synchronous flush ran.</summary>
        public int ReleaseCalls { get; private set; }

        /// <summary>How many variant (upscale-namespace) sessions are resident.</summary>
        public int VariantSessionCount
        {
            get
            {
                lock (_lock)
                {
                    return _sessions.Keys.Count(key => key != DefaultVariant);
                }
            }
        }

        public InferenceSession GetOrCreateSession(string modelPath) =>
            GetOrCreateSessionCore(modelPath, DefaultVariant);

        public InferenceSession GetOrCreateSession(string modelPath, string variant) =>
            GetOrCreateSessionCore(modelPath, variant);

        public SessionLease AcquireSession(string modelPath, string? variant = null)
        {
            string key = variant ?? DefaultVariant;
            lock (_lock)
            {
                bool created = !_sessions.ContainsKey(key);
                InferenceSession session = GetOrCreateSessionCore(modelPath, key);
                Acquisitions.Add((key, created, session));
                return new SessionLease(session, created, static () => { });
            }
        }

        public int GetEffectiveSessionCapacity() => capacity;

        public IReadOnlyList<string> GetResidentUpscaleSessionVariants()
        {
            lock (_lock)
            {
                return _sessions.Keys.Where(key => key != DefaultVariant).ToList();
            }
        }

        public InferenceSession CreateSession(string modelPath) => new(modelPath);

        public void InvalidateSession(string modelPath)
        {
            lock (_lock)
            {
                DisposeAllLocked();
            }
        }

        public void InvalidateAllSessions() => InvalidateSession(modelPath);

        public void ReleaseCachedSessions()
        {
            lock (_lock)
            {
                ReleaseCalls++;
                DisposeAllLocked();
            }
        }

        private void DisposeAllLocked()
        {
            foreach (InferenceSession session in _sessions.Values)
            {
                session.Dispose();
                Disposed.Add(session);
            }

            _sessions.Clear();
        }

        private InferenceSession GetOrCreateSessionCore(string modelPath, string variant)
        {
            lock (_lock)
            {
                if (!_sessions.TryGetValue(variant, out InferenceSession? session))
                {
                    session = new InferenceSession(modelPath);
                    _sessions[variant] = session;
                }

                return session;
            }
        }

        public GpuBackend GetEffectiveBackend() => GpuBackend.CPU;

        public IDisposable EnterInferenceScope() => NoOpScope.Instance;

        public void Dispose()
        {
            lock (_lock)
            {
                DisposeAllLocked();
            }
        }

        private sealed class NoOpScope : IDisposable
        {
            public static readonly NoOpScope Instance = new();

            public void Dispose() { }
        }
    }

    /// <summary>
    /// An engine with the device seams queued (zeros and nulls by default, so no host figure leaks
    /// into a plan or a measurement) and an injectable fault at the engine-to-tiler boundary.
    /// </summary>
    private sealed class SeamEngine(
        IOnnxSessionFactory sessionFactory,
        IOptions<UpscalerConfig> config,
        IDeviceMemoryCalibrator calibrator,
        ILogger<OnnxUpscaleEngine> logger
    ) : OnnxUpscaleEngine(sessionFactory, config, calibrator, logger)
    {
        public Queue<long> ProcessReadings { get; } = new();

        public Exception? TilerFault { get; init; }

        public int TilerFaultsLeft { get; set; }

        public int TilerFaultsThrown { get; private set; }

        protected internal override long? ReadProcessMemoryBytes(int deviceId)
        {
            lock (ProcessReadings)
            {
                return ProcessReadings.Count > 0 ? ProcessReadings.Dequeue() : null;
            }
        }

        protected internal override (long VramUsed, long GttUsed) ReadDeviceMemoryUsage(
            int deviceId
        ) => (0, 0);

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
            if (TilerFaultsLeft > 0)
            {
                TilerFaultsLeft--;
                TilerFaultsThrown++;
                throw TilerFault!;
            }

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
    }
}
