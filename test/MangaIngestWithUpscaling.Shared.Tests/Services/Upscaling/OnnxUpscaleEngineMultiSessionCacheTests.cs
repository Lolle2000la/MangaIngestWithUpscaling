using System.Reflection;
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

    /// <summary>
    /// The budget the recording engine's <see cref="OnnxUpscaleEngine.ReadAutoVramBudget"/> seam
    /// returns when the config does not pin <c>MemoryBudgetBytes</c>: large enough for the tiny
    /// model that the whole page is a single tile, so the footprint under test is that one grid's.
    /// </summary>
    private const long FixedBudget = 4L * 1024 * 1024 * 1024;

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

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Probes_AboveCapacityOne_NeverFetchTheDefaultNamespaceForTheUpscaler()
    {
        // Above capacity one the default namespace's single slot belongs to the detector and the
        // calibrator. Fetching the upscaler through the one-argument path for the dtype or the
        // usability probe would keep a second copy of the model's weights resident beside the
        // variants — unaccounted in the budget fallback, and evictable by the detector's next
        // fetch. The probes must run on temporary un-cached sessions instead: one build per probe
        // cache entry (per process, not per page), never a resident duplicate.
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, Scale);
        var factory = new MultiSessionFactory(modelPath, capacity: 3);
        var engine = new SeamEngine(
            factory,
            Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        await RunPageAsync(engine, "1.webp", Width, Height);
        await RunPageAsync(engine, "2.webp", Width, Height); // same shape: the variant is reused

        // The one-argument fetch was never taken for the upscaler…
        Assert.Equal(0, factory.DefaultNamespaceFetches);
        // …and the probes' temporary sessions were built: one dtype probe and one usability probe
        // on page 1; page 2 hits both caches and builds nothing.
        Assert.Equal(2, factory.UncachedSessions.Count);
        // …and they did not leak: each probe disposes its temporary session when it returns
        // (the engine's using), so none stays resident beside the variants afterwards.  ORT's
        // InferenceSession exposes no public disposal state, so the flag its Dispose() sets is
        // read reflectively; a future ORT renaming it fails this loudly, not vacuously.
        Assert.All(factory.UncachedSessions, session =>
            Assert.True(IsDisposed(session), "the probe leaked its temporary session")
        );
        // The page itself ran on the variant cache alone, and the second page reused it.
        Assert.Equal(1, factory.VariantSessionCount);
        Assert.Equal(2, factory.Acquisitions.Count);
        Assert.False(factory.Acquisitions[1].Created);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProbePaths_AtCapacityOne_KeepFetchingTheDefaultNamespaceSession()
    {
        // At capacity one the probes keep their default-namespace session: the usability probe
        // and the page's own fetch use the one-argument GetOrCreateSession, while the dtype probe
        // leases that session through AcquireSession so a recreated session is visible to the
        // headroom residency marker. The temporary-session probe paths exist only above capacity
        // one, where a resident duplicate would actually cost memory — they must not leak into
        // this path.
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, Scale);
        var factory = new MultiSessionFactory(modelPath, capacity: 1);
        var engine = new SeamEngine(
            factory,
            Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        await RunPageAsync(engine, "1.webp", Width, Height);

        // One fetch each for the usability probe and the page's session; the dtype probe leased
        // the already-created default-namespace session.
        Assert.Equal(2, factory.DefaultNamespaceFetches);
        (string Variant, bool Created, InferenceSession _) = Assert.Single(factory.Acquisitions);
        Assert.False(Created);
        Assert.Empty(factory.UncachedSessions);
        Assert.Equal(0, factory.VariantSessionCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StaleVariantFigure_IsDropped_WhenTheFactoryEvictsTheSessionOnItsOwn()
    {
        // The budget fallback discounts the sum of the predicted peaks of every variant the
        // engine has run and the factory still holds. The factory can drop a variant between
        // pages — an LRU eviction, a demotion flush — without the engine seeing it; a figure
        // left behind for it would keep being charged and over-discount the budget the other
        // tenants are entitled to. Page 1 runs shape A, page 2 shape B (both resident), the
        // factory evicts A on its own, and page 3's budget read must discount B's figure alone —
        // not A's plus B's.
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, Scale);
        var factory = new MultiSessionFactory(modelPath, capacity: 3);
        var engine = new SeamEngine(
            factory,
            Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        long peakA = ExpectedFootprint(modelPath, Width, Height);
        long peakB = ExpectedFootprint(modelPath, WiderWidth, Height);
        Assert.True(peakA > 0, "the predicted peak must be positive for the sum to over-discount");
        Assert.True(peakB > 0);

        await RunPageAsync(engine, "1.webp", Width, Height); // shape A resident
        await RunPageAsync(engine, "2.webp", WiderWidth, Height); // shape B resident
        string variantA = factory.Acquisitions[0].Variant;
        factory.EvictResidentVariant(variantA); // the factory's own decision, unseen by the engine
        await RunPageAsync(engine, "3.webp", Width, Height); // shape A again

        // One budget read per page. Page 1 holds nothing yet; page 2 discounts A alone; page 3
        // must discount B alone — A's figure is stale the moment the factory evicted it. Without
        // the reconciliation the sum would charge A's grid too (peakA + peakB), which is what
        // this pins down.
        Assert.Equal(3, engine.OwnSessionBytesSeen.Count);
        Assert.Equal(0, engine.OwnSessionBytesSeen[0]);
        Assert.Equal(peakA, engine.OwnSessionBytesSeen[1]);
        Assert.Equal(peakB, engine.OwnSessionBytesSeen[2]);
    }

    /// <summary>
    /// The predicted peak the engine records for the grid a page of the given size runs: the
    /// planner's split for that page, recomputed here from the same inputs so the test pins the
    /// figure rather than "something positive" — a discount built from the wrong grid would size
    /// the next page against the wrong memory.
    /// </summary>
    private static long ExpectedFootprint(string modelPath, int width, int height)
    {
        long modelSizeBytes = new FileInfo(modelPath).Length;
        OnnxTiler.TileSplit split = OnnxTiler.PlanTileSplit(
            width,
            height,
            Scale,
            modelPath,
            FixedBudget,
            modelSizeBytes,
            IsFp16(modelPath)
        );

        return OnnxTiler.PredictTilePeakBytes(
            split,
            Scale,
            modelPath,
            modelSizeBytes,
            IsFp16(modelPath)
        );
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
    /// Whether an <see cref="InferenceSession"/> has been disposed.  ORT exposes no public
    /// disposal state, and the engine disposes the probes' temporary sessions itself rather
    /// than through the factory, so the test reads the private flag ORT's own <c>Dispose()</c>
    /// sets.  A future ORT that renames the field fails the calling test loudly instead of
    /// passing vacuously.
    /// </summary>
    private static bool IsDisposed(InferenceSession session)
    {
        FieldInfo? field = typeof(InferenceSession).GetField(
            "_disposed",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        if (field is null)
        {
            throw new InvalidOperationException(
                "InferenceSession._disposed was not found: the pinned Microsoft.ML.OnnxRuntime "
                    + "version no longer matches this check."
            );
        }

        return (bool)field.GetValue(session)!;
    }

    /// <summary>
    /// A factory double with a variant dimension: sessions are keyed by (model full path, variant)
    /// — the same composite the real factory keys its cache with, normalized with
    /// <see cref="Path.GetFullPath"/> the same way — and the one-argument path keeps a separate
    /// default-namespace entry, mirroring the real factory's split. Records every acquisition so
    /// the tests can pin which variant a page ran under and whether it was fresh, every
    /// one-argument fetch so a probe test can prove the default namespace was left alone above
    /// capacity one, and every un-cached session so a probe test can count the temporary sessions
    /// the engine builds for its probes there.
    /// </summary>
    private sealed class MultiSessionFactory(string modelPath, int capacity) : IOnnxSessionFactory
    {
        private const string DefaultVariant = "__default__";
        private readonly Lock _lock = new();

        private readonly Dictionary<
            (string ModelPath, string Variant),
            InferenceSession
        > _sessions = new();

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

        /// <summary>How often the one-argument <see cref="GetOrCreateSession"/> was called.</summary>
        public int DefaultNamespaceFetches { get; private set; }

        /// <summary>Every session <see cref="CreateSession"/> handed out, in order.</summary>
        public List<InferenceSession> UncachedSessions { get; } = [];

        /// <summary>How many variant (upscale-namespace) sessions are resident.</summary>
        public int VariantSessionCount
        {
            get
            {
                lock (_lock)
                {
                    return _sessions.Keys.Count(key => key.Variant != DefaultVariant);
                }
            }
        }

        public InferenceSession GetOrCreateSession(string modelPath)
        {
            lock (_lock)
            {
                DefaultNamespaceFetches++;
            }

            return GetOrCreateSessionCore(modelPath, DefaultVariant);
        }

        public InferenceSession GetOrCreateSession(string modelPath, string variant) =>
            GetOrCreateSessionCore(modelPath, variant);

        public SessionLease AcquireSession(string modelPath, string? variant = null)
        {
            string key = variant ?? DefaultVariant;
            lock (_lock)
            {
                (string ModelPath, string Variant) cacheKey = (Path.GetFullPath(modelPath), key);
                bool created = !_sessions.ContainsKey(cacheKey);
                InferenceSession session = GetOrCreateSessionCore(modelPath, key);
                Acquisitions.Add((key, created, session));
                return new SessionLease(session, created, static () => { });
            }
        }

        public int GetEffectiveSessionCapacity() => capacity;

        public IReadOnlyList<(string ModelPath, string Variant)> GetResidentUpscaleSessionVariants()
        {
            lock (_lock)
            {
                return
                [
                    .. _sessions
                        .Keys.Where(key => key.Variant != DefaultVariant)
                        .Select(key => (key.ModelPath, key.Variant)),
                ];
            }
        }

        public InferenceSession CreateSession(string modelPath)
        {
            InferenceSession session = new(modelPath);
            lock (_lock)
            {
                UncachedSessions.Add(session);
            }

            return session;
        }

        /// <summary>
        /// Drops one resident variant the way the factory's own LRU does — the session leaves the
        /// cache (and is disposed) without the engine seeing it — so a test can pin that the
        /// engine's budget figures are reconciled against the factory's resident state instead of
        /// accumulating across evictions.
        /// </summary>
        public void EvictResidentVariant(string variant)
        {
            lock (_lock)
            {
                List<(string ModelPath, string Variant)> evicted =
                [
                    .. _sessions.Keys.Where(key => key.Variant == variant),
                ];
                foreach ((string ModelPath, string Variant) key in evicted)
                {
                    InferenceSession session = _sessions[key];
                    _sessions.Remove(key);
                    session.Dispose();
                    Disposed.Add(session);
                }
            }
        }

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
                (string ModelPath, string Variant) cacheKey = (
                    Path.GetFullPath(modelPath),
                    variant
                );
                if (!_sessions.TryGetValue(cacheKey, out InferenceSession? session))
                {
                    session = new InferenceSession(modelPath);
                    _sessions[cacheKey] = session;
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

        /// <summary>
        /// Every discount the engine asked the budget to apply, in order. Empty while the config
        /// pins <c>MemoryBudgetBytes</c> — an explicit budget is the operator's own number and is
        /// never discounted.
        /// </summary>
        public List<long> OwnSessionBytesSeen { get; } = [];

        public Exception? TilerFault { get; init; }

        public int TilerFaultsLeft { get; set; }

        public int TilerFaultsThrown { get; private set; }

        protected internal override long ReadAutoVramBudget(int deviceId, long ownSessionBytes)
        {
            lock (OwnSessionBytesSeen)
            {
                OwnSessionBytesSeen.Add(ownSessionBytes);
            }

            return FixedBudget;
        }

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
