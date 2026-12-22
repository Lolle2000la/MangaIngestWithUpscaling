using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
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
/// Whole-CBZ local grouping scheduler: preprocessing metadata (or a cheap header read when absent)
/// drives a session-key plan, pages run in grouped order while the assembled archive keeps the
/// descriptor order, and the observed session feeds next-use hints and optional preloading.
/// </summary>
public class OnnxUpscaleEngineGroupingTests : IDisposable
{
    private readonly string _root;
    private readonly string _modelsDir;
    private readonly string _spoolDir;
    private readonly string _workDir;
    private readonly string _modelPath;
    private readonly List<OnnxSessionFactory> _innerFactories = [];
    private readonly List<IDisposable> _wrappers = [];

    public OnnxUpscaleEngineGroupingTests()
    {
        _root = Directory.CreateTempSubdirectory("onnx_engine_grouping").FullName;
        _modelsDir = Path.Combine(_root, "models");
        _spoolDir = Path.Combine(_root, "spool");
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_modelsDir);
        Directory.CreateDirectory(_workDir);
        _modelPath = TinyOnnxModel.WriteNearestUpscaler(_modelsDir, scale: 2, fp16: false);
    }

    public void Dispose()
    {
        foreach (IDisposable wrapper in _wrappers)
        {
            try
            {
                wrapper.Dispose();
            }
            catch { }
        }

        foreach (OnnxSessionFactory factory in _innerFactories)
        {
            try
            {
                factory.Dispose();
            }
            catch { }
        }

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_WithPreprocessingMetadata_GroupsPagesButAssemblesInIndexOrder()
    {
        // Pages: gray A, colour, gray A again, gray different height. Grouping by metadata key runs
        // [0,2,1,3] while the archive keeps names/pixels in original index order.
        string source = CreateCbz(
            "group.cbz",
            new PageSpec("1.png", 20, 30, 10, IsGray: true),
            new PageSpec("2.png", 20, 30, 200, IsGray: false),
            new PageSpec("3.png", 20, 30, 30, IsGray: true),
            new PageSpec("4.png", 24, 32, 40, IsGray: true)
        );
        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["1.png"] = new("1.png", 20, 30, true, true),
            // Leading ./ and backslashes must normalize to the archive's entry name.
            ["./2.png"] = new("2.png", 20, 30, false, true),
            ["3.png"] = new("3.png", 20, 30, true, true),
            ["4.png"] = new("4.png", 24, 32, true, true),
        };
        string output = Path.Combine(_workDir, "group-out.cbz");

        var (engine, _, _) = CreateEngine(
            CreateConfig(pageGrouping: true),
            backend: GpuBackend.CPU,
            capacity: 3
        );
        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Png,
            null,
            null,
            CreateContext("group-1", source, output, metadata),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(new[] { 10, 30, 200, 40 }, engine.InferenceOrder);
        using ZipArchive archive = ZipFile.OpenRead(output);
        List<ZipArchiveEntry> pages = archive
            .Entries.Where(entry => entry.Name.Length > 0)
            .OrderBy(entry => entry.FullName, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(new[] { "1.png", "2.png", "3.png", "4.png" }, pages.Select(p => p.FullName));
        Assert.Equal(new byte[] { 10, 200, 30, 40 }, pages.Select(ReadFirstPixel).ToArray());
        Assert.Equal(
            new (int Width, int Height)[] { (40, 60), (40, 60), (40, 60), (48, 64) },
            pages.Select(ReadEntrySize).ToArray()
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_GroupingDisabled_RunsOriginalOrder()
    {
        string source = CreateCbz(
            "sequential.cbz",
            new PageSpec("1.png", 20, 30, 10, IsGray: true),
            new PageSpec("2.png", 20, 30, 200, IsGray: false),
            new PageSpec("3.png", 20, 30, 30, IsGray: true)
        );
        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["1.png"] = new("1.png", 20, 30, true, true),
            ["2.png"] = new("2.png", 20, 30, false, true),
            ["3.png"] = new("3.png", 20, 30, true, true),
        };
        string output = Path.Combine(_workDir, "sequential-out.cbz");

        var (engine, _, _) = CreateEngine(
            CreateConfig(pageGrouping: false),
            backend: GpuBackend.CPU,
            capacity: 3
        );
        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Png,
            null,
            null,
            CreateContext("group-2", source, output, metadata),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(new[] { 10, 200, 30 }, engine.InferenceOrder);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_LowConfidencePagesStaySingletons()
    {
        // Pages 0 and 2 share every field and would group if trustworthy; both are marked
        // low-confidence, so the plan must stay in original order rather than [0,2,1].
        string source = CreateCbz(
            "lowconfidence.cbz",
            new PageSpec("1.png", 20, 30, 10, IsGray: true),
            new PageSpec("2.png", 20, 30, 50, IsGray: true),
            new PageSpec("3.png", 20, 30, 30, IsGray: true)
        );
        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["1.png"] = new("1.png", 20, 30, true, HasConfidence: false),
            ["2.png"] = new("2.png", 20, 30, true, HasConfidence: true),
            ["3.png"] = new("3.png", 20, 30, true, HasConfidence: false),
        };
        string output = Path.Combine(_workDir, "lowconfidence-out.cbz");

        var (engine, _, _) = CreateEngine(
            CreateConfig(pageGrouping: true),
            backend: GpuBackend.CPU,
            capacity: 3
        );
        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Png,
            null,
            null,
            CreateContext("group-3", source, output, metadata),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(new[] { 10, 50, 30 }, engine.InferenceOrder);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_WithoutMetadata_HeaderReadStaysLowConfidenceAndSequential()
    {
        string source = CreateCbz(
            "header.cbz",
            new PageSpec("1.png", 20, 30, 10, IsGray: true),
            new PageSpec("2.png", 20, 30, 200, IsGray: false),
            new PageSpec("3.png", 20, 30, 30, IsGray: true)
        );
        string output = Path.Combine(_workDir, "header-out.cbz");

        var (engine, _, _) = CreateEngine(
            CreateConfig(pageGrouping: true),
            backend: GpuBackend.CPU,
            capacity: 3
        );
        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Png,
            null,
            null,
            CreateContext("group-4", source, output, metadata: null),
            TestContext.Current.CancellationToken
        );

        // Header-only metadata is never confident, so the same-dims pages must not be grouped.
        Assert.Equal(new[] { 10, 200, 30 }, engine.InferenceOrder);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_ObservedModelMismatch_ReplansAndHintsObservedModel()
    {
        // The provisional hint picks the first candidate (a corrupt 2x_ file); the page actually
        // resolves to the working model. The mismatch must replan remaining pages and map the
        // observed session (not the provisional hint) into hints.
        File.WriteAllBytes(Path.Combine(_modelsDir, "2x_broken.onnx"), [1, 2, 3, 4]);
        string source = CreateCbz(
            "mismatch.cbz",
            new PageSpec("1.png", 20, 30, 10, IsGray: true),
            new PageSpec("2.png", 20, 30, 20, IsGray: true),
            new PageSpec("3.png", 20, 30, 200, IsGray: false)
        );
        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["1.png"] = new("1.png", 20, 30, true, true),
            ["2.png"] = new("2.png", 20, 30, true, true),
            ["3.png"] = new("3.png", 20, 30, false, true),
        };
        string output = Path.Combine(_workDir, "mismatch-out.cbz");

        var (engine, _, factory) = CreateEngine(
            CreateConfig(pageGrouping: true),
            backend: GpuBackend.CPU,
            capacity: 3
        );
        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Png,
            null,
            null,
            CreateContext("group-mismatch", source, output, metadata),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(new[] { 10, 20, 200 }, engine.InferenceOrder);
        Assert.NotNull(engine.LastObservedUpscaleSession);
        var lastObserved = engine.LastObservedUpscaleSession!.Value;
        Assert.Equal(_modelPath, lastObserved.ModelPath);
        Assert.Contains(factory.HintSets, hints =>
            hints.Count == 1
            && hints[0].ModelPath == _modelPath
            && hints[0].Variant == lastObserved.Variant
        );
        Assert.DoesNotContain(factory.HintSets.SelectMany(hints => hints), hint =>
            hint.ModelPath.EndsWith("2x_broken.onnx", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_SetsHintsForObservedUpcomingSessionAndClearsBeforeRelease()
    {
        // Order A, B, C, A with grouping disabled. After A is observed, the trailing A is a known
        // upcoming session; B and C stay unknown and are skipped. Hints are cleared before the
        // synchronous session release in the chapter finally.
        string source = CreateCbz(
            "hints.cbz",
            new PageSpec("1.png", 20, 30, 10, IsGray: true),
            new PageSpec("2.png", 70, 30, 20, IsGray: true),
            new PageSpec("3.png", 20, 130, 30, IsGray: true),
            new PageSpec("4.png", 20, 30, 40, IsGray: true)
        );
        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["1.png"] = new("1.png", 20, 30, true, true),
            ["2.png"] = new("2.png", 70, 30, true, true),
            ["3.png"] = new("3.png", 20, 130, true, true),
            ["4.png"] = new("4.png", 20, 30, true, true),
        };
        string output = Path.Combine(_workDir, "hints-out.cbz");

        var (engine, _, factory) = CreateEngine(
            CreateConfig(pageGrouping: false, preloadSessions: false),
            backend: GpuBackend.CPU,
            capacity: 3
        );
        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Png,
            null,
            null,
            CreateContext("group-5", source, output, metadata),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(new[] { 10, 20, 30, 40 }, engine.InferenceOrder);
        Assert.NotNull(engine.LastObservedUpscaleSession);
        var lastObserved = engine.LastObservedUpscaleSession!.Value;
        Assert.Contains(factory.HintSets, hints =>
            hints.Count == 1
            && hints[0].ModelPath == _modelPath
            && hints[0].Variant == lastObserved.Variant
            && hints[0].Distance == 0
        );
        Assert.Empty(factory.Preloads);

        int clearIndex = factory.Events.LastIndexOf("ClearHints");
        int releaseIndex = factory.Events.LastIndexOf("ReleaseCachedSessions");
        Assert.True(clearIndex >= 0, "chapter finally did not clear the session hints");
        Assert.True(releaseIndex >= 0, "chapter finally did not release factory sessions");
        Assert.True(
            clearIndex < releaseIndex,
            "hints must be cleared before the synchronous session release"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_PreloadsNextKnownNonResidentSessionWhenEnabledAndSlack()
    {
        // Five distinct pages A,B,C,A,B with grouping disabled and capacity 2: hints protect the
        // nearer upcoming A/B, so acquiring C evicts the farther hinted B; when A runs, B is the
        // next upcoming observed session and is no longer resident. With preloading enabled and VRAM
        // slack the engine preloads B between page A's inference and page B's inference.
        string source = CreateCbz(
            "preload.cbz",
            new PageSpec("1.png", 20, 30, 10, IsGray: true),
            new PageSpec("2.png", 70, 30, 20, IsGray: true),
            new PageSpec("3.png", 20, 130, 30, IsGray: true),
            new PageSpec("4.png", 20, 30, 40, IsGray: true),
            new PageSpec("5.png", 70, 30, 50, IsGray: true)
        );
        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["1.png"] = new("1.png", 20, 30, true, true),
            ["2.png"] = new("2.png", 70, 30, true, true),
            ["3.png"] = new("3.png", 20, 130, true, true),
            ["4.png"] = new("4.png", 20, 30, true, true),
            ["5.png"] = new("5.png", 70, 30, true, true),
        };
        string output = Path.Combine(_workDir, "preload-out.cbz");

        var (engine, _, factory) = CreateEngine(
            CreateConfig(pageGrouping: false, preloadSessions: true),
            backend: GpuBackend.CUDA,
            capacity: 2,
            preloadSessionsOnInner: true,
            vramSlack: true
        );
        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Png,
            null,
            null,
            CreateContext("group-6", source, output, metadata),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(new[] { 10, 20, 30, 40, 50 }, engine.InferenceOrder);
        Assert.NotNull(engine.LastObservedUpscaleSession);
        var lastObserved = engine.LastObservedUpscaleSession!.Value;
        (string ModelPath, string Variant) preloaded = Assert.Single(factory.Preloads);
        Assert.Equal(_modelPath, preloaded.ModelPath);
        Assert.Equal(lastObserved.Variant, preloaded.Variant);

        // Preload happened after page 4's inference and before page 5's inference.
        Assert.Equal(
            new[] { "tiler:10", "tiler:20", "tiler:30", "tiler:40", "preload", "tiler:50" },
            engine.Timeline
        );
    }

    [Theory]
    [InlineData(false, GpuBackend.CUDA, 2, true)]
    [InlineData(true, GpuBackend.CPU, 2, true)]
    [InlineData(true, GpuBackend.CUDA, 1, true)]
    [InlineData(true, GpuBackend.CUDA, 2, false)]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_DoesNotPreloadWhenAnyGateIsClosed(
        bool preloadSessions,
        GpuBackend backend,
        int capacity,
        bool vramSlack
    )
    {
        string source = CreateCbz(
            $"nogate-{preloadSessions}-{backend}-{capacity}-{vramSlack}.cbz",
            new PageSpec("1.png", 20, 30, 10, IsGray: true),
            new PageSpec("2.png", 70, 30, 20, IsGray: true),
            new PageSpec("3.png", 20, 130, 30, IsGray: true),
            new PageSpec("4.png", 20, 30, 40, IsGray: true),
            new PageSpec("5.png", 70, 30, 50, IsGray: true)
        );
        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["1.png"] = new("1.png", 20, 30, true, true),
            ["2.png"] = new("2.png", 70, 30, true, true),
            ["3.png"] = new("3.png", 20, 130, true, true),
            ["4.png"] = new("4.png", 20, 30, true, true),
            ["5.png"] = new("5.png", 70, 30, true, true),
        };
        string output = Path.Combine(
            _workDir,
            $"nogate-{preloadSessions}-{backend}-{capacity}-{vramSlack}-out.cbz"
        );

        var (engine, _, factory) = CreateEngine(
            CreateConfig(pageGrouping: false, preloadSessions: preloadSessions),
            backend: backend,
            capacity: capacity,
            preloadSessionsOnInner: preloadSessions,
            vramSlack: vramSlack
        );
        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Png,
            null,
            null,
            CreateContext(
                $"gate-{preloadSessions}-{backend}-{capacity}-{vramSlack}",
                source,
                output,
                metadata
            ),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(new[] { 10, 20, 30, 40, 50 }, engine.InferenceOrder);
        Assert.Empty(factory.Preloads);
    }

    private UpscalerConfig CreateConfig(bool pageGrouping, bool preloadSessions = false) =>
        new()
        {
            ModelsDirectory = _modelsDir,
            SpoolDirectory = _spoolDir,
            UseCPU = true,
            MemoryBudgetBytes = "4GiB",
            ImageFormatConversionRules = [],
            EnableSmartDownscale = false,
            PageGrouping = pageGrouping,
            PreloadSessions = preloadSessions,
        };

    private (TestEngine Engine, PageSpoolStore Store, RecordingSessionFactory Factory) CreateEngine(
        UpscalerConfig config,
        GpuBackend backend,
        int capacity,
        bool preloadSessionsOnInner = false,
        bool vramSlack = true
    )
    {
        IOptions<UpscalerConfig> options = Options.Create(config);
        var inner = new OnnxSessionFactory(options, NullLogger<OnnxSessionFactory>.Instance)
        {
            CapacityResolverOverride = _ => capacity,
        };
        if (preloadSessionsOnInner)
        {
            inner.PreloadBackendOverride = () => backend;
        }

        _innerFactories.Add(inner);
        var factory = new RecordingSessionFactory(inner, backend, capacity);
        _wrappers.Add(factory);
        var store = new PageSpoolStore(options, NullLogger<PageSpoolStore>.Instance);
        var engine = new TestEngine(factory, options, store, NullLogger<OnnxUpscaleEngine>.Instance)
        {
            VramSlack = vramSlack,
        };
        factory.OnPreload = () => engine.RecordTimeline("preload");
        return (engine, store, factory);
    }

    private PageUpscaleSpoolContext CreateContext(
        string taskKey,
        string sourcePath,
        string destinationIdentity,
        IReadOnlyDictionary<string, PreprocessedPageMetadata>? metadata
    ) =>
        new(
            taskKey,
            Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(sourcePath))
            ),
            destinationIdentity,
            PipelineFingerprint: null,
            SourcePath: sourcePath,
            PageMetadata: metadata
        );

    private string CreateCbz(string fileName, params PageSpec[] pages)
    {
        string path = Path.Combine(_workDir, fileName);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (PageSpec page in pages)
        {
            byte[] bytes = page.IsGray
                ? CreateGrayPng(page.Width, page.Height, page.Id)
                : CreateColourPng(page.Width, page.Height, page.Id);
            ZipArchiveEntry entry = archive.CreateEntry(page.Name, CompressionLevel.Optimal);
            using Stream stream = entry.Open();
            stream.Write(bytes);
        }

        return path;
    }

    private static byte[] CreateGrayPng(int width, int height, byte value)
    {
        byte[] pixels = new byte[width * height];
        Array.Fill(pixels, value);
        using Image image = Image.NewFromMemory(pixels, width, height, 1, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".png");
    }

    private static byte[] CreateColourPng(int width, int height, byte id)
    {
        byte[] pixels = new byte[width * height * 3];
        for (int i = 0; i < width * height; i++)
        {
            pixels[i * 3] = id;
            pixels[i * 3 + 1] = 10;
            pixels[i * 3 + 2] = 10;
        }

        using Image image = Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".png");
    }

    private static byte ReadFirstPixel(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        using Image image = Image.NewFromBuffer(buffer.ToArray());
        return image[0].WriteToMemory<byte>()[0];
    }

    private static (int Width, int Height) ReadEntrySize(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        using Image image = Image.NewFromBuffer(buffer.ToArray());
        return (image.Width, image.Height);
    }

    private sealed record PageSpec(string Name, int Width, int Height, byte Id, bool IsGray);

    private sealed class TestEngine(
        IOnnxSessionFactory sessionFactory,
        IOptions<UpscalerConfig> config,
        PageSpoolStore pageSpoolStore,
        ILogger<OnnxUpscaleEngine> logger
    )
        : OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            logger,
            pageSpoolStore
        )
    {
        private readonly List<int> _inferenceOrder = [];
        private readonly List<string> _timeline = [];

        public IReadOnlyList<int> InferenceOrder
        {
            get
            {
                lock (_inferenceOrder)
                {
                    return _inferenceOrder.ToArray();
                }
            }
        }

        public IReadOnlyList<string> Timeline
        {
            get
            {
                lock (_timeline)
                {
                    return _timeline.ToArray();
                }
            }
        }

        public bool VramSlack { get; set; } = true;

        public void RecordTimeline(string entry)
        {
            lock (_timeline)
            {
                _timeline.Add(entry);
            }
        }

        protected internal override long ReadAutoVramBudget(int deviceId, long ownSessionBytes) =>
            4L * 1024 * 1024 * 1024;

        protected internal override long? ReadProcessMemoryBytes(int deviceId) => null;

        protected internal override (long VramUsed, long GttUsed) ReadDeviceMemoryUsage(
            int deviceId
        ) => (0, 0);

        protected internal override bool HasVramSlackForPreload(
            long estimatedBytes,
            int deviceId
        ) => VramSlack && estimatedBytes > 0;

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
            cancellationToken.ThrowIfCancellationRequested();
            byte id = rgbBytes[0];
            lock (_inferenceOrder)
            {
                _inferenceOrder.Add(id);
            }
            RecordTimeline($"tiler:{id}");

            int outWidth = checked(width * scale);
            int outHeight = checked(height * scale);
            byte[] output = new byte[checked(outWidth * outHeight * 3)];
            Array.Fill(output, id);
            return output;
        }
    }

    private sealed class RecordingSessionFactory(
        OnnxSessionFactory inner,
        GpuBackend backend,
        int capacity
    ) : IOnnxSessionFactory
    {
        public List<IReadOnlyList<SessionUseHint>> HintSets { get; } = [];
        public List<string> Events { get; } = [];
        public List<(string ModelPath, string Variant)> Preloads { get; } = [];
        public Action? OnPreload { get; set; }

        public InferenceSession GetOrCreateSession(string modelPath) =>
            inner.GetOrCreateSession(modelPath);

        public InferenceSession GetOrCreateSession(string modelPath, string variant) =>
            inner.GetOrCreateSession(modelPath, variant);

        public InferenceSession CreateSession(string modelPath) => inner.CreateSession(modelPath);

        public void InvalidateSession(string modelPath) => inner.InvalidateSession(modelPath);

        public void InvalidateAllSessions() => inner.InvalidateAllSessions();

        public void ReleaseCachedSessions()
        {
            Events.Add("ReleaseCachedSessions");
            inner.ReleaseCachedSessions();
        }

        public GpuBackend GetEffectiveBackend() => backend;

        public GpuBackend DemoteBackend(GpuBackend failed) => failed;

        public IDisposable EnterInferenceScope() => inner.EnterInferenceScope();

        public SessionLease AcquireSession(string modelPath, string? variant = null) =>
            inner.AcquireSession(modelPath, variant);

        public int GetEffectiveSessionCapacity() => capacity;

        public IReadOnlyList<(
            string ModelPath,
            string Variant
        )> GetResidentUpscaleSessionVariants() => inner.GetResidentUpscaleSessionVariants();

        public long UpscaleSessionHintEpoch => inner.UpscaleSessionHintEpoch;

        public void SetUpscaleSessionHints(IReadOnlyList<SessionUseHint> hints)
        {
            HintSets.Add(hints);
            Events.Add("SetHints");
            inner.SetUpscaleSessionHints(hints);
        }

        public void ClearUpscaleSessionHints()
        {
            Events.Add("ClearHints");
            inner.ClearUpscaleSessionHints();
        }

        public bool TryPreloadUpscaleSession(
            string modelPath,
            string variant,
            CancellationToken cancellationToken = default
        )
        {
            Preloads.Add((modelPath, variant));
            OnPreload?.Invoke();
            return true;
        }

        public void Dispose()
        {
            // The inner factory is disposed by the test fixture's own list.
        }
    }
}
