using System.Reflection;
using System.Text;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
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
/// Size-aware GPU AVIF reservation planning, proactive idle-session eviction and the reactive
/// one-shot retry, driven through deterministic engine/factory seams: no GPU, no NVML and no
/// real AVIF encode. Sessions are real tiny-model ONNX sessions so the CPU fallback paths remain
/// genuine wherever the GPU path is not taken.
/// </summary>
public class OnnxUpscaleEngineGpuAvifEvictionTests : IDisposable
{
    private const int Width = 256;
    private const int Height = 288;
    private const int Scale = 2;
    private const long MiB = 1024L * 1024;
    private const long FixedBudget = 8L * 1024 * 1024 * 1024;
    private const long HighFree = 64L * 1024 * 1024 * 1024;
    private const long LowFree = 1L * 1024 * 1024 * 1024;
    private const long EnoughFree = 4L * 1024 * 1024 * 1024;

    /// <summary>A 12 GiB card's total VRAM — the smallest capacity the GPU AVIF headroom must fit.</summary>
    private const long Card12GiB = 12L * 1024 * 1024 * 1024;

    /// <summary>A 16 GiB card's total VRAM.</summary>
    private const long Card16GiB = 16L * 1024 * 1024 * 1024;

    private const long OutputPixels = (long)Width * Height * Scale * Scale;

    private static readonly byte[] FakeAvifBytes = Encoding.UTF8.GetBytes("GPU-AVIF-EVICTION");

    private readonly string _tempDir;
    private readonly string _modelPath;
    private readonly string _fullModelPath;
    private readonly List<EvictionSessionFactory> _factories = [];

    public OnnxUpscaleEngineGpuAvifEvictionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"onnx_engine_evict_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, Scale);
        _fullModelPath = Path.GetFullPath(_modelPath);
    }

    public void Dispose()
    {
        AvifGpuNative.BackendOverride.Value = null;
        foreach (EvictionSessionFactory factory in _factories)
        {
            try
            {
                factory.Dispose();
            }
            catch { }
        }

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
    public async Task ProactiveEviction_WhenFreeBelowNeed_EvictsAndReadsBaselinesAfter()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(_fullModelPath, PlannedWholePageVariant(factory));
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);

        EvictionSeamEngine engine = CreateEngine(factory);
        factory.Events = engine.Events;
        engine.NvmlFree.Enqueue((true, LowFree));
        engine.NvmlFree.Enqueue((true, EnoughFree));

        string outputPath = Path.Combine(_tempDir, "proactive.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Equal(2, engine.NvmlReads);
        (
            int MaxToEvict,
            int KeepAtLeast,
            string? ProtectPath,
            string? ProtectVariant,
            int Returned
        ) call = Assert.Single(factory.Evictions);
        Assert.Equal(1, call.MaxToEvict);
        Assert.Equal(1, call.KeepAtLeast);
        Assert.Equal(_fullModelPath, call.ProtectPath);
        Assert.Equal(PlannedWholePageVariant(factory), call.ProtectVariant);
        Assert.Equal(1, call.Returned);

        // Proactive eviction happened before the page baselines were read.
        int evictIndex = engine.Events.IndexOf("evict");
        int gpuIndex = engine.Events.IndexOf("gpu");
        int deviceIndex = engine.Events.FindIndex(evictIndex + 1, e => e == "device");
        int processIndex = engine.Events.FindIndex(evictIndex + 1, e => e == "process");
        Assert.True(evictIndex >= 0, "expected an eviction event");
        Assert.InRange(deviceIndex, evictIndex + 1, gpuIndex - 1);
        Assert.InRange(processIndex, evictIndex + 1, gpuIndex - 1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenFreeAboveNeed_DoesNotQueryResidentsOrEvict()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(_fullModelPath, PlannedWholePageVariant(factory));
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        EvictionSeamEngine engine = CreateEngine(factory);
        factory.Events = engine.Events;

        string outputPath = Path.Combine(_tempDir, "enough_free.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(1, engine.NvmlReads);
        Assert.Empty(factory.Evictions);
        Assert.True(File.Exists(outputPath));
        int gpuIndex = engine.Events.IndexOf("gpu");
        Assert.DoesNotContain("residents", engine.Events.Take(gpuIndex));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenNvmlUnavailable_SkipsEvictionAndSucceeds()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        EvictionSeamEngine engine = CreateEngine(factory);
        engine.DefaultNvmlFree = (false, 0);

        string outputPath = Path.Combine(_tempDir, "nvml_unavailable.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(1, engine.NvmlReads);
        Assert.Empty(factory.Evictions);
        Assert.Equal(1, engine.GpuCalls);
        Assert.True(File.Exists(outputPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenPlannedVariantAbsent_KeepsZeroAndProtectsPlannedKey()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other1.onnx"), "CUDA|fp32|64x64|2x");
        factory.SeedResident(Path.Combine(_tempDir, "other2.onnx"), "CUDA|fp32|96x64|2x");
        factory.EvictionResults.Enqueue(1);
        EvictionSeamEngine engine = CreateEngine(factory);
        engine.NvmlFree.Enqueue((true, LowFree));
        engine.NvmlFree.Enqueue((true, EnoughFree));

        string outputPath = Path.Combine(_tempDir, "absent_variant.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        string planned = PlannedWholePageVariant(factory);
        (
            int MaxToEvict,
            int KeepAtLeast,
            string? ProtectPath,
            string? ProtectVariant,
            int Returned
        ) call = Assert.Single(factory.Evictions);
        Assert.Equal(1, call.MaxToEvict);
        Assert.Equal(0, call.KeepAtLeast);
        Assert.Equal(_fullModelPath, call.ProtectPath);
        Assert.Equal(planned, call.ProtectVariant);
        Assert.Equal(1, call.Returned);
        Assert.Equal(1, engine.GpuCalls);
        Assert.True(File.Exists(outputPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenOnlyPlannedResident_RespectsFloorWithoutEvicting()
    {
        // The page's need is 1536 MiB (1280 MiB encode floor + 256 MiB headroom) and free is 1 GiB.
        // The planned variant is the only resident, so there is nothing idle to evict and the page
        // must fall back to the CPU tiler instead of attempting the GPU encode. The memory-driven
        // warning is logged once per process; the CPU fallback happens for each page.
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(_fullModelPath, PlannedWholePageVariant(factory));
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.NvmlFree.Enqueue((true, LowFree));
        engine.NvmlFree.Enqueue((true, LowFree));

        string outputPath = Path.Combine(_tempDir, "floor.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );
        string secondOutputPath = Path.Combine(_tempDir, "floor_second.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            secondOutputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine.NvmlReads);
        Assert.Empty(factory.Evictions);
        Assert.Equal(0, engine.GpuCalls);
        Assert.Equal(2, engine.CpuTilerCalls);
        Assert.True(File.Exists(outputPath));
        Assert.True(File.Exists(secondOutputPath));
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(secondOutputPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            1,
            logger.Warnings.Count(w =>
                w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
            )
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
            && w.Contains("free device memory", StringComparison.Ordinal)
            && w.Contains("1536 MB", StringComparison.Ordinal)
        );
        // The fallback dropped the GPU reservation: the page ran with the full 8 GiB budget
        // (8192 MB) rather than the smaller planned budget with the encode reserved out.
        Assert.Contains(logger.Debugs, d =>
            d.Contains("budget: 8192 MB", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenIdleEvictedButFreeRemainsShort_FallsBackToCpu()
    {
        // The planned variant is resident and one idle session can be evicted, but evicting it only
        // lifts free from 1 GiB to 1408 MiB — still under the 1536 MiB needed. Once nothing is left
        // to evict the page must fall back to the CPU tiler rather than attempt the GPU encode.
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(_fullModelPath, PlannedWholePageVariant(factory));
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.NvmlFree.Enqueue((true, LowFree));
        engine.NvmlFree.Enqueue((true, 1408 * MiB));

        string outputPath = Path.Combine(_tempDir, "evict_short.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine.NvmlReads);
        Assert.Equal(0, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        (
            int MaxToEvict,
            int KeepAtLeast,
            string? ProtectPath,
            string? ProtectVariant,
            int Returned
        ) call = Assert.Single(factory.Evictions);
        Assert.Equal(1, call.MaxToEvict);
        Assert.Equal(1, call.KeepAtLeast);
        Assert.Equal(_fullModelPath, call.ProtectPath);
        Assert.Equal(PlannedWholePageVariant(factory), call.ProtectVariant);
        Assert.Equal(1, call.Returned);
        Assert.True(File.Exists(outputPath));
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
            && w.Contains("free device memory", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenPlannedVariantAbsent_NeedIncludesPlannedSessionPeak()
    {
        // With the planned variant absent the planned session will allocate a fresh arena, so the
        // need must cover the encode estimate + headroom + the session's predicted tile peak.
        long baseNeed =
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(OutputPixels, wholePage: true)
            + AvifGpuSelection.EvictionHeadroomBytes;
        long tilePeak = OnnxTiler.PredictTilePeakBytes(
            new OnnxTiler.TileSplit(1, 1, Width, Height),
            Scale,
            _modelPath,
            new FileInfo(_modelPath).Length,
            isFp16: true,
            profile: null
        );
        Assert.True(tilePeak > 0);

        // Scenario A: free covers the encode need but not encode + planned session peak; evicting
        // the one idle session succeeds but the post-eviction free is still only the encode need,
        // so the page must fall back to the CPU tiler.
        {
            AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
            EvictionSessionFactory factory = new();
            factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
            factory.EvictionResults.Enqueue(1);
            RecordingLogger logger = new();
            EvictionSeamEngine engine = CreateEngine(factory, logger);
            engine.NvmlFree.Enqueue((true, baseNeed));
            engine.NvmlFree.Enqueue((true, baseNeed));

            string outputPath = Path.Combine(_tempDir, "absent_short.avif");
            await engine.UpscaleFileAsync(
                CreateColorJpeg(),
                outputPath,
                Scale,
                CompressionFormat.Avif,
                quality: 80,
                TestContext.Current.CancellationToken
            );

            Assert.Equal(2, engine.NvmlReads);
            Assert.Equal(0, engine.GpuCalls);
            Assert.Equal(1, engine.CpuTilerCalls);
            (
                int MaxToEvict,
                int KeepAtLeast,
                string? ProtectPath,
                string? ProtectVariant,
                int Returned
            ) call = Assert.Single(factory.Evictions);
            Assert.Equal(1, call.Returned);
            Assert.True(File.Exists(outputPath));
            Assert.NotEqual(
                FakeAvifBytes,
                await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
            );
            Assert.Contains(logger.Warnings, w =>
                w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
            );
        }

        // Scenario B: one byte past encode + planned session peak takes the upper-bound fast path.
        {
            AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
            EvictionSessionFactory factory = new();
            factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
            RecordingLogger logger = new();
            EvictionSeamEngine engine = CreateEngine(factory, logger);
            engine.NvmlFree.Enqueue((true, baseNeed + tilePeak + MiB));

            string outputPath = Path.Combine(_tempDir, "absent_enough.avif");
            await engine.UpscaleFileAsync(
                CreateColorJpeg(),
                outputPath,
                Scale,
                CompressionFormat.Avif,
                quality: 80,
                TestContext.Current.CancellationToken
            );

            Assert.Equal(1, engine.NvmlReads);
            Assert.Equal(1, engine.GpuCalls);
            Assert.Equal(0, engine.CpuTilerCalls);
            Assert.Empty(factory.Evictions);
            Assert.Equal(
                FakeAvifBytes,
                await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
            );
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenForcedTileSizeInsufficient_KeepsForcedGridOnCpuTiler()
    {
        // A configured TileSize is a manual grid: when the headroom check falls back to the CPU
        // tiler, the forced grid must survive rather than be replanned under the larger CPU budget.
        foreach (int tileSize in new[] { 128, -1 })
        {
            AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
            EvictionSessionFactory factory = new();
            RecordingLogger logger = new();
            EvictionSeamEngine engine = CreateEngine(
                factory,
                logger,
                config: new UpscalerConfig
                {
                    ModelsDirectory = _tempDir,
                    UseCPU = true,
                    TileSize = tileSize,
                }
            );
            engine.NvmlFree.Enqueue((true, LowFree));

            string outputPath = Path.Combine(_tempDir, $"forced_fallback_{tileSize}.avif");
            await engine.UpscaleFileAsync(
                CreateColorJpeg(),
                outputPath,
                Scale,
                CompressionFormat.Avif,
                quality: 80,
                TestContext.Current.CancellationToken
            );

            OnnxTiler.TileSplit expected =
                tileSize > 0
                    ? OnnxTiler.TileSplit.For(Width, Height, tileSize)
                    : OnnxTiler.TileSplit.For(Width, Height, 0);
            Assert.Equal(0, engine.GpuCalls);
            Assert.Equal(1, engine.CpuTilerCalls);
            OnnxTiler.TileSplit cpuSplit = Assert.Single(engine.CpuSplits);
            Assert.Equal(expected, cpuSplit);
            Assert.True(File.Exists(outputPath));
            Assert.NotEqual(
                FakeAvifBytes,
                await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
            );
            Assert.Contains(logger.Warnings, w =>
                w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
            );
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenCapacityOneAndShapeResident_IgnoresSessionPeak()
    {
        // Capacity 1 reports no upscale-namespace cache entries, so residency must come from the
        // engine's registered shape. After the first page registers the 1x1 shape, a second page
        // with free equal to the encode need only (below encode + session peak) must still run on
        // the GPU: the shape-reusing session allocates nothing new.
        long baseNeed =
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(OutputPixels, wholePage: true)
            + AvifGpuSelection.EvictionHeadroomBytes;
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new() { Capacity = 1 };
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.NvmlFree.Enqueue((true, HighFree));
        engine.NvmlFree.Enqueue((true, baseNeed));

        string firstOutput = Path.Combine(_tempDir, "cap1_first.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            firstOutput,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );
        string secondOutput = Path.Combine(_tempDir, "cap1_second.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            secondOutput,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine.GpuCalls);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Empty(factory.Evictions);
        Assert.Equal(2, engine.NvmlReads);
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(firstOutput, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(secondOutput, TestContext.Current.CancellationToken)
        );
        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenNvmlRereadFails_FallsBackToCpuWithClearWarning()
    {
        // The initial NVML read is below the 1536 MiB need; evicting the one idle session succeeds
        // but the post-eviction re-read fails. Treating that as insufficient is the conservative
        // choice, and the warning must say the re-read failed rather than print a misleading "0 MB".
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(_fullModelPath, PlannedWholePageVariant(factory));
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.NvmlFree.Enqueue((true, LowFree));
        engine.NvmlFree.Enqueue((false, 0));

        string outputPath = Path.Combine(_tempDir, "reread_failed.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine.NvmlReads);
        Assert.Equal(0, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        (
            int MaxToEvict,
            int KeepAtLeast,
            string? ProtectPath,
            string? ProtectVariant,
            int Returned
        ) call = Assert.Single(factory.Evictions);
        Assert.Equal(1, call.Returned);
        Assert.True(File.Exists(outputPath));
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
            && w.Contains("could not be re-read", StringComparison.Ordinal)
            && w.Contains("1536 MB", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Warnings, w => w.Contains("(0 MB)", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenCapacityOneAndShapeNotRegistered_FallsBackToCpu()
    {
        // A fresh capacity-1 engine has registered no shape yet, so the first page will build a
        // new session and allocate its arena. Free equal to the encode need only is therefore not
        // enough (the session peak is missing) and the page falls back to the CPU tiler.
        long baseNeed =
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(OutputPixels, wholePage: true)
            + AvifGpuSelection.EvictionHeadroomBytes;
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new() { Capacity = 1 };
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.NvmlFree.Enqueue((true, baseNeed));

        string outputPath = Path.Combine(_tempDir, "cap1_short.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(1, engine.NvmlReads);
        Assert.Equal(0, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        Assert.Empty(factory.Evictions);
        Assert.True(File.Exists(outputPath));
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProactiveEviction_WhenCapacityOneDefaultSessionDropped_FallsBackToCpu()
    {
        // After the first page the 1x1 shape is registered and its session is resident, so the
        // capacity-1 marker is set. If the default-namespace session is then evicted (the detector,
        // calibrator or another model replaced it), the next page's metadata probe re-creates it; a
        // recreated session has not allocated this shape's arena yet, so with free equal to the
        // encode need only (below encode + session peak) the page must fall back to the CPU tiler.
        long baseNeed =
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(OutputPixels, wholePage: true)
            + AvifGpuSelection.EvictionHeadroomBytes;
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new() { Capacity = 1 };
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.NvmlFree.Enqueue((true, HighFree));
        engine.NvmlFree.Enqueue((true, baseNeed));

        string firstOutput = Path.Combine(_tempDir, "cap1_dropped_first.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            firstOutput,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        // Simulate another default-namespace user evicting the single cached session.
        factory.DropDefaultSession(_modelPath);

        string secondOutput = Path.Combine(_tempDir, "cap1_dropped_second.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            secondOutput,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine.NvmlReads);
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(firstOutput, TestContext.Current.CancellationToken)
        );
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(secondOutput, TestContext.Current.CancellationToken)
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TwelveGiBCard_EvictionFreesEnoughForGpuAvif_Proceeds()
    {
        // A 12 GiB card: another session and the desktop leave ~1 GiB free before the check, and
        // evicting that idle session lifts free to ~11.5 GiB — comfortably over the 1536 MiB need,
        // so the GPU encode proceeds.
        const long BeforeFree = 1L * 1024 * 1024 * 1024;
        const long AfterFree = 11L * 1024 * 1024 * 1024 + 512L * 1024 * 1024;
        Assert.True(BeforeFree < Card12GiB);
        Assert.True(AfterFree < Card12GiB);

        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(_fullModelPath, PlannedWholePageVariant(factory));
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.NvmlFree.Enqueue((true, BeforeFree));
        engine.NvmlFree.Enqueue((true, AfterFree));

        string outputPath = Path.Combine(_tempDir, "card12_proceed.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine.NvmlReads);
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TwelveGiBCard_AfterMaxEvictionStillShort_FallsBackToCpu()
    {
        // A 12 GiB card whose only idle session holds a little memory: evicting it leaves ~1.4 GiB
        // free, still below the 1536 MiB need. The page must fall back instead of attempting the GPU
        // encode and descending to a failed floor.
        const long AfterEvictionFree = 1408 * MiB;
        Assert.True(AfterEvictionFree < Card12GiB);

        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(_fullModelPath, PlannedWholePageVariant(factory));
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.NvmlFree.Enqueue((true, LowFree));
        engine.NvmlFree.Enqueue((true, AfterEvictionFree));

        string outputPath = Path.Combine(_tempDir, "card12_short.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine.NvmlReads);
        Assert.Equal(0, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.True(File.Exists(outputPath));
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            1,
            logger.Warnings.Count(w =>
                w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SixteenGiBCard_WithRoomAfterEviction_Proceeds()
    {
        // A 16 GiB card with the same pre-eviction squeeze (~1 GiB free) has plenty of headroom after
        // eviction (~14 GiB), so the GPU path is taken.
        const long BeforeFree = 1L * 1024 * 1024 * 1024;
        const long AfterFree = 14L * 1024 * 1024 * 1024;
        Assert.True(AfterFree < Card16GiB);

        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(_fullModelPath, PlannedWholePageVariant(factory));
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.NvmlFree.Enqueue((true, BeforeFree));
        engine.NvmlFree.Enqueue((true, AfterFree));

        string outputPath = Path.Combine(_tempDir, "card16_proceed.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine.NvmlReads);
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task NonAvifNonCudaAndNetVipsPaths_NeverReadNvmlOrEvict()
    {
        // WebP on a CUDA backend.
        {
            AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
            EvictionSessionFactory factory = new();
            factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
            factory.EvictionResults.Enqueue(1);
            EvictionSeamEngine engine = CreateEngine(factory);
            engine.NvmlFree.Enqueue((true, LowFree));

            string outputPath = Path.Combine(_tempDir, "webp.webp");
            await engine.UpscaleFileAsync(
                CreateColorJpeg(),
                outputPath,
                Scale,
                CompressionFormat.Webp,
                quality: 80,
                TestContext.Current.CancellationToken
            );

            Assert.Equal(0, engine.NvmlReads);
            Assert.Empty(factory.Evictions);
            Assert.Empty(engine.Reservations);
            Assert.Equal(0, engine.GpuCalls);
            Assert.Equal(1, engine.CpuTilerCalls);
            Assert.True(File.Exists(outputPath));
        }

        // AVIF pinned to the NetVips encoder.
        {
            AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
            EvictionSessionFactory factory = new();
            factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
            factory.EvictionResults.Enqueue(1);
            EvictionSeamEngine engine = CreateEngine(
                factory,
                config: new UpscalerConfig
                {
                    ModelsDirectory = _tempDir,
                    UseCPU = true,
                    AvifEncoder = AvifEncoder.NetVips,
                }
            );
            engine.NvmlFree.Enqueue((true, LowFree));

            string outputPath = Path.Combine(_tempDir, "netvips.avif");
            await engine.UpscaleFileAsync(
                CreateColorJpeg(),
                outputPath,
                Scale,
                CompressionFormat.Avif,
                quality: 80,
                TestContext.Current.CancellationToken
            );

            Assert.Equal(0, engine.NvmlReads);
            Assert.Empty(factory.Evictions);
            Assert.Empty(engine.Reservations);
            Assert.Equal(0, engine.GpuCalls);
            Assert.Equal(1, engine.CpuTilerCalls);
            Assert.True(File.Exists(outputPath));
        }

        // AVIF on a non-CUDA backend.
        {
            AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
            EvictionSessionFactory factory = new() { Backend = GpuBackend.CPU };
            factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CPU|fp32|64x64|2x");
            factory.EvictionResults.Enqueue(1);
            EvictionSeamEngine engine = CreateEngine(factory);
            engine.NvmlFree.Enqueue((true, LowFree));

            string outputPath = Path.Combine(_tempDir, "cpu_backend.avif");
            await engine.UpscaleFileAsync(
                CreateColorJpeg(),
                outputPath,
                Scale,
                CompressionFormat.Avif,
                quality: 80,
                TestContext.Current.CancellationToken
            );

            Assert.Equal(0, engine.NvmlReads);
            Assert.Empty(factory.Evictions);
            Assert.Empty(engine.Reservations);
            Assert.Equal(0, engine.GpuCalls);
            Assert.Equal(1, engine.CpuTilerCalls);
            Assert.True(File.Exists(outputPath));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveRetry_AfterOnePartialEviction_RetriesSameSplitOnGpu()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        factory.Events = engine.Events;
        engine.GpuResponse = call =>
            call == 1
                ? throw new OutOfMemoryException("simulated GPU AVIF allocation failure")
                : (FakeAvifBytes, true, default);

        string outputPath = Path.Combine(_tempDir, "reactive_retry.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        string expectedVariant = PlannedWholePageVariant(factory);
        Assert.Equal(2, engine.GpuCalls);
        Assert.Equal(engine.GpuSplits[0], engine.GpuSplits[1]);
        Assert.Equal(new OnnxTiler.TileSplit(1, 1, Width, Height), engine.GpuSplits[0]);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Equal(0, factory.ReleaseCalls);
        Assert.Equal(0, factory.InvalidateCalls);
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );

        (
            int MaxToEvict,
            int KeepAtLeast,
            string? ProtectPath,
            string? ProtectVariant,
            int Returned
        ) call = Assert.Single(factory.Evictions);
        Assert.Equal(1, call.MaxToEvict);
        Assert.Equal(1, call.KeepAtLeast);
        Assert.Equal(_fullModelPath, call.ProtectPath);
        Assert.Equal(expectedVariant, call.ProtectVariant);
        Assert.Contains(logger.Warnings, w =>
            w.Contains("idle session eviction freed device memory", StringComparison.Ordinal)
        );

        // Baseline reread after eviction and before the retry's GPU call.
        List<int> gpuIndexes = engine
            .Events.Select((e, i) => (e, i))
            .Where(x => x.e == "gpu")
            .Select(x => x.i)
            .ToList();
        Assert.Equal(2, gpuIndexes.Count);
        int evictIndex = engine.Events.IndexOf("evict");
        Assert.InRange(evictIndex, gpuIndexes[0] + 1, gpuIndexes[1] - 1);
        Assert.Contains(
            engine.Events.Skip(evictIndex + 1).Take(gpuIndexes[1] - evictIndex - 1),
            e => e == "device"
        );
        Assert.Contains(
            engine.Events.Skip(evictIndex + 1).Take(gpuIndexes[1] - evictIndex - 1),
            e => e == "process"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveRetry_WhenEvictionLeavesFreeBelowNeed_FallsBackToCpu()
    {
        // The proactive check sees enough free memory, so the page attempts the GPU encode and hits
        // an allocation failure. The reactive eviction then frees a session, but live free memory is
        // only 1408 MiB afterwards — still under the 1536 MiB the encode needs (1280 MiB floor +
        // 256 MiB headroom). The page must fall back to the CPU tiler instead of retrying or halving.
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.GpuResponse = _ =>
            throw new OutOfMemoryException("simulated GPU AVIF allocation failure");
        engine.NvmlFree.Enqueue((true, EnoughFree)); // proactive
        engine.NvmlFree.Enqueue((true, LowFree)); // reactive before
        engine.NvmlFree.Enqueue((true, 1408 * MiB)); // reactive after: still short

        string outputPath = Path.Combine(_tempDir, "reactive_short.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine.NvmlReads);
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.Equal(0, factory.ReleaseCalls);
        Assert.Equal(0, factory.InvalidateCalls);
        Assert.True(File.Exists(outputPath));
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
            && w.Contains("free device memory", StringComparison.Ordinal)
            && w.Contains("1408 MB", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("Memory pressure encountered", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("idle session eviction freed device memory", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveRetry_AfterRetryFailsAndFreeStillShort_FallsBackToCpu()
    {
        // The reactive eviction lifts free memory enough to allow one same-grid GPU retry, and that
        // retry fails too. On that second failure the engine reads NVML and finds free still below
        // the encode need, so it falls back to the CPU tiler rather than halving toward the floor.
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.GpuResponse = call =>
            call <= 2
                ? throw new OutOfMemoryException("simulated GPU AVIF allocation failure")
                : (FakeAvifBytes, true, default);
        engine.NvmlFree.Enqueue((true, EnoughFree)); // proactive
        engine.NvmlFree.Enqueue((true, LowFree)); // reactive before
        engine.NvmlFree.Enqueue((true, EnoughFree)); // reactive after: retry allowed
        engine.NvmlFree.Enqueue((true, LowFree)); // second failure check: still short

        string outputPath = Path.Combine(_tempDir, "reactive_retry_short.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(4, engine.NvmlReads);
        Assert.Equal(2, engine.GpuCalls);
        Assert.Equal(engine.GpuSplits[0], engine.GpuSplits[1]);
        Assert.Equal(1, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.Equal(0, factory.ReleaseCalls);
        Assert.Equal(0, factory.InvalidateCalls);
        Assert.True(File.Exists(outputPath));
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            1,
            logger.Warnings.Count(w =>
                w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
            )
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("idle session eviction freed device memory", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("Memory pressure encountered", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("persists at", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveRetry_WhenOnlyPostEvictionNvmlReadSucceedsAndIsShort_FallsBackToCpu()
    {
        // The pre-eviction NVML read fails but the post-eviction read succeeds and shows 1408 MiB,
        // below the 1536 MiB encode need. That alone is enough to know a retry cannot fit, so the
        // page falls back to the CPU tiler.
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.GpuResponse = _ =>
            throw new OutOfMemoryException("simulated GPU AVIF allocation failure");
        engine.NvmlFree.Enqueue((true, EnoughFree)); // proactive
        engine.NvmlFree.Enqueue((false, 0)); // reactive before: unavailable
        engine.NvmlFree.Enqueue((true, 1408 * MiB)); // reactive after: still short

        string outputPath = Path.Combine(_tempDir, "reactive_after_only_short.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine.NvmlReads);
        Assert.Equal(1, engine.GpuCalls);
        Assert.Equal(1, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.Equal(0, factory.ReleaseCalls);
        Assert.Equal(0, factory.InvalidateCalls);
        Assert.True(File.Exists(outputPath));
        Assert.NotEqual(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("Memory pressure encountered", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveRetry_WhenNvmlUnavailable_RetriesAfterEviction()
    {
        // Both reactive NVML reads fail. With no post-eviction figure the old evidence stands: an
        // actual eviction justifies the one same-grid retry, which then succeeds.
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.GpuResponse = call =>
            call == 1
                ? throw new OutOfMemoryException("simulated GPU AVIF allocation failure")
                : (FakeAvifBytes, true, default);
        engine.NvmlFree.Enqueue((true, HighFree)); // proactive
        engine.NvmlFree.Enqueue((false, 0)); // reactive before: unavailable
        engine.NvmlFree.Enqueue((false, 0)); // reactive after: unavailable

        string outputPath = Path.Combine(_tempDir, "reactive_nvml_unavailable.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine.NvmlReads);
        Assert.Equal(2, engine.GpuCalls);
        Assert.Equal(engine.GpuSplits[0], engine.GpuSplits[1]);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.DoesNotContain(logger.Warnings, w =>
            w.Contains("GPU AVIF encoder cannot be used", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveRetry_WhenNvmlUnavailableAndNothingEvicted_FallsThroughToHalving()
    {
        // NVML is unavailable for the reactive reads and the eviction returns 0: there is no
        // evidence the retry could fit, so the old descent halves the grid and succeeds there.
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.GpuResponse = call =>
            call == 1
                ? throw new OutOfMemoryException("simulated GPU AVIF allocation failure")
                : (FakeAvifBytes, true, default);
        engine.NvmlFree.Enqueue((true, HighFree)); // proactive
        engine.NvmlFree.Enqueue((false, 0)); // reactive before: unavailable
        engine.NvmlFree.Enqueue((false, 0)); // reactive after: unavailable

        string outputPath = Path.Combine(_tempDir, "reactive_nvml_unavailable_halve.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine.NvmlReads);
        Assert.Equal(2, engine.GpuCalls);
        Assert.Equal(new OnnxTiler.TileSplit(1, 1, Width, Height), engine.GpuSplits[0]);
        Assert.Equal(new OnnxTiler.TileSplit(2, 2, 128, 144), engine.GpuSplits[1]);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.True(factory.ReleaseCalls > 0, "the halving flush should have run");
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("Memory pressure encountered", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveEviction_DoesNotRunForDeviceFault_DescendsToHalvedGrid()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.GpuResponse = call =>
            call == 1
                ? throw OnnxFailure("Fail", "CUDA error: an illegal memory access was encountered")
                : (FakeAvifBytes, true, default);

        string outputPath = Path.Combine(_tempDir, "device_fault.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        // A device/driver fault is not an allocation failure: proactive/reactive eviction must not
        // run, and the existing halving descent recovers the page on the next grid.
        Assert.Empty(factory.Evictions);
        Assert.Equal(2, engine.GpuCalls);
        Assert.Equal(new OnnxTiler.TileSplit(1, 1, Width, Height), engine.GpuSplits[0]);
        Assert.Equal(new OnnxTiler.TileSplit(2, 2, 128, 144), engine.GpuSplits[1]);
        Assert.True(factory.ReleaseCalls > 0, "the halving flush should have run");
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("Memory pressure encountered", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveRetry_OnlyOncePerSplit_ThenHalvesAndSucceeds()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        factory.EvictionResults.Enqueue(0);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(factory, logger);
        engine.GpuResponse = call =>
            call <= 2
                ? throw new OutOfMemoryException("simulated GPU AVIF allocation failure")
                : (FakeAvifBytes, true, default);

        string outputPath = Path.Combine(_tempDir, "reactive_descent.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine.GpuCalls);
        Assert.Equal(engine.GpuSplits[0], engine.GpuSplits[1]);
        Assert.Equal(new OnnxTiler.TileSplit(1, 1, Width, Height), engine.GpuSplits[0]);
        Assert.Equal(new OnnxTiler.TileSplit(2, 2, 128, 144), engine.GpuSplits[2]);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.Equal(1, factory.ReleaseCalls);
        Assert.Equal(
            FakeAvifBytes,
            await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken)
        );
        Assert.Contains(logger.Warnings, w =>
            w.Contains("Memory pressure encountered", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveRetry_OnFloorGrid_RetriesOnceThenFailsAndInvalidates()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other.onnx"), "CUDA|fp32|64x64|2x");
        factory.EvictionResults.Enqueue(1);
        factory.EvictionResults.Enqueue(0);
        RecordingLogger logger = new();
        EvictionSeamEngine engine = CreateEngine(
            factory,
            logger,
            config: new UpscalerConfig
            {
                ModelsDirectory = _tempDir,
                UseCPU = true,
                TileSize = 128,
            }
        );
        engine.GpuResponse = _ =>
            throw new OutOfMemoryException("simulated floor allocation failure");

        string outputPath = Path.Combine(_tempDir, "floor_oom.avif");
        await Assert.ThrowsAsync<OutOfMemoryException>(() =>
            engine.UpscaleFileAsync(
                CreateColorJpeg(),
                outputPath,
                Scale,
                CompressionFormat.Avif,
                quality: 80,
                TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(2, engine.GpuCalls);
        Assert.Equal(engine.GpuSplits[0], engine.GpuSplits[1]);
        Assert.Equal(0, engine.CpuTilerCalls);
        Assert.Single(factory.Evictions);
        Assert.Equal(1, factory.InvalidateCalls);
        Assert.False(File.Exists(outputPath));
        Assert.Contains(logger.Warnings, w => w.Contains("persists at", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReactiveRetry_PersistentAfterHalving_ReachesFloorAndInvalidates()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(Path.Combine(_tempDir, "other1.onnx"), "CUDA|fp32|64x64|2x");
        factory.SeedResident(Path.Combine(_tempDir, "other2.onnx"), "CUDA|fp32|96x64|2x");
        factory.EvictionResults.Enqueue(1);
        factory.EvictionResults.Enqueue(0);
        EvictionSeamEngine engine = CreateEngine(factory);
        engine.GpuResponse = _ =>
            throw new OutOfMemoryException("simulated persistent allocation failure");

        string outputPath = Path.Combine(_tempDir, "descent_floor.avif");
        await Assert.ThrowsAsync<OutOfMemoryException>(() =>
            engine.UpscaleFileAsync(
                CreateColorJpeg(),
                outputPath,
                Scale,
                CompressionFormat.Avif,
                quality: 80,
                TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(3, engine.GpuCalls);
        Assert.Equal(engine.GpuSplits[0], engine.GpuSplits[1]);
        Assert.NotEqual(engine.GpuSplits[0], engine.GpuSplits[2]);
        // After the halving flush the only resident session is the new attempt's own, so it is the
        // floor to keep and the factory's eviction seam is not called again.
        Assert.Single(factory.Evictions);
        Assert.Equal(1, factory.InvalidateCalls);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ExplicitMemoryBudget_AppliesSizeAwareReservation()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        EvictionSeamEngine engine = CreateEngine(
            factory,
            config: new UpscalerConfig
            {
                ModelsDirectory = _tempDir,
                UseCPU = true,
                MemoryBudgetBytes = "8 GiB",
            }
        );

        string outputPath = Path.Combine(_tempDir, "explicit_budget.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(0, engine.AutoBudgetCalls);
        Assert.Equal(3, engine.Reservations.Count);
        Assert.All(engine.Reservations, call =>
        {
            Assert.Equal(FixedBudget, call.Budget);
            Assert.True(call.GpuActive);
            Assert.Equal(OutputPixels, call.OutputPixels);
            Assert.Equal(
                FixedBudget - AvifGpuSelection.EstimateGpuAvifEncodeBytes(OutputPixels, false),
                call.Result
            );
        });
        Assert.False(engine.Reservations[0].WholePage);
        Assert.True(engine.Reservations[1].WholePage);
        Assert.True(engine.Reservations[2].WholePage);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ForcedTileSize_ReservationStaysTiledAndMultiTileGridRuns()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        EvictionSeamEngine engine = CreateEngine(
            factory,
            config: new UpscalerConfig
            {
                ModelsDirectory = _tempDir,
                UseCPU = true,
                MemoryBudgetBytes = "8 GiB",
                TileSize = 128,
            }
        );

        string outputPath = Path.Combine(_tempDir, "forced_tiles.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine.Reservations.Count);
        Assert.All(engine.Reservations, call =>
        {
            Assert.False(call.WholePage);
            Assert.True(call.GpuActive);
            Assert.Equal(OutputPixels, call.OutputPixels);
            Assert.Equal(
                FixedBudget - AvifGpuSelection.EstimateGpuAvifEncodeBytes(OutputPixels, false),
                call.Result
            );
        });
        OnnxTiler.TileSplit split = Assert.Single(engine.GpuSplits);
        Assert.True(split.Columns > 1 || split.Rows > 1);
        Assert.Equal(new OnnxTiler.TileSplit(2, 3, 128, 96), split);
        Assert.Equal(0, engine.CpuTilerCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WholePageReplan_BypassesStickyPlanOnceAndFinalBudgetUsesTiledEstimate()
    {
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        EvictionSeamEngine engine = CreateEngine(
            factory,
            config: new UpscalerConfig
            {
                ModelsDirectory = _tempDir,
                UseCPU = true,
                MemoryBudgetBytes = "8 GiB",
            }
        );
        long modelSizeBytes = new FileInfo(_modelPath).Length;
        var singlePass = new OnnxTiler.TileSplit(1, 1, Width, Height);
        long peak = OnnxTiler.PredictTilePeakBytes(
            singlePass,
            Scale,
            _modelPath,
            modelSizeBytes,
            isFp16: true,
            profile: null
        );
        OnnxTiler.TileSplit expectedFreshPlan = OnnxTiler.PlanTileSplit(
            Width,
            Height,
            Scale,
            _modelPath,
            peak,
            modelSizeBytes,
            isFp16: true,
            profile: null
        );
        Assert.NotEqual(singlePass, expectedFreshPlan);

        // At wholeBudget = peak the sticky-plan rule would keep the 1x1 plan (peak <= 1.05*peak),
        // while a fresh PlanTileSplit rejects the single pass (its 0.9 safety fraction) and splits
        // the page. The second pass must therefore bypass sticky reuse and return expectedFreshPlan.
        engine.ReservationResponse = (_, _, wholePage) =>
            wholePage ? peak : FixedBudget - AvifGpuSelection.GpuReservationBytes;

        string outputPath = Path.Combine(_tempDir, "whole_replan.avif");
        await engine.UpscaleFileAsync(
            CreateColorJpeg(),
            outputPath,
            Scale,
            CompressionFormat.Avif,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine.Reservations.Count);
        Assert.False(engine.Reservations[0].WholePage);
        Assert.True(engine.Reservations[1].WholePage);
        Assert.Equal(peak, engine.Reservations[1].Result);
        Assert.False(engine.Reservations[2].WholePage);
        OnnxTiler.TileSplit split = Assert.Single(engine.GpuSplits);
        Assert.NotEqual(singlePass, split);
        Assert.Equal(expectedFreshPlan, split);
        Assert.Equal(0, engine.CpuTilerCalls);
    }

    private EvictionSeamEngine CreateEngine(
        EvictionSessionFactory factory,
        ILogger<OnnxUpscaleEngine>? logger = null,
        UpscalerConfig? config = null
    )
    {
        if (!_factories.Contains(factory))
        {
            _factories.Add(factory);
        }

        return new(
            factory,
            Options.Create(
                config ?? new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
            ),
            Substitute.For<IDeviceMemoryCalibrator>(),
            logger ?? NullLogger<OnnxUpscaleEngine>.Instance
        );
    }

    private string PlannedWholePageVariant(EvictionSessionFactory factory)
    {
        (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(
            new OnnxTiler.TileSplit(1, 1, Width, Height)
        );
        return SessionKey.ForUpscale(
            factory.GetEffectiveBackend(),
            isFp16: true,
            paddedWidth,
            paddedHeight,
            Scale
        );
    }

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
        string path = Path.Combine(_tempDir, $"engine_evict_{Guid.NewGuid():N}.jpg");
        image.WriteToFile(path, new VOption());
        return path;
    }

    /// <summary>
    /// A scripted session factory: real tiny-model sessions in the upscale namespace keyed by
    /// (full model path, variant), a seeded/observable resident list, and scripted eviction results
    /// that remove unprotected residents the way the real factory disposes evicted sessions.
    /// </summary>
    private sealed class EvictionSessionFactory : IOnnxSessionFactory
    {
        private readonly Lock _lock = new();
        private readonly List<(string ModelPath, string Variant)> _residents = [];
        private readonly Dictionary<
            (string ModelPath, string Variant),
            InferenceSession
        > _sessions = new();

        public GpuBackend Backend { get; set; } = GpuBackend.CUDA;

        public int Capacity { get; set; } = 3;

        public Queue<int> EvictionResults { get; } = new();

        public List<(
            int MaxToEvict,
            int KeepAtLeast,
            string? ProtectPath,
            string? ProtectVariant,
            int Returned
        )> Evictions { get; } = [];

        public List<string>? Events { get; set; }

        public int ReleaseCalls { get; private set; }

        public int InvalidateCalls { get; private set; }

        public void SeedResident(string modelPath, string variant)
        {
            lock (_lock)
            {
                (string ModelPath, string Variant) key = (SafeFullPath(modelPath), variant);
                if (!_residents.Contains(key))
                {
                    _residents.Add(key);
                }
            }
        }

        /// <summary>
        /// Drops the default-namespace session (keyed <c>(path, "")</c>) the way another
        /// default-namespace user on a capacity-1 cache would replace or evict it.
        /// </summary>
        public void DropDefaultSession(string modelPath)
        {
            lock (_lock)
            {
                (string ModelPath, string Variant) key = (SafeFullPath(modelPath), string.Empty);
                if (_sessions.Remove(key, out InferenceSession? session))
                {
                    session.Dispose();
                }

                _residents.Remove(key);
            }
        }

        public InferenceSession GetOrCreateSession(string modelPath) =>
            GetOrCreateCore(modelPath, string.Empty);

        public InferenceSession GetOrCreateSession(string modelPath, string variant) =>
            GetOrCreateCore(modelPath, variant);

        private InferenceSession GetOrCreateCore(string modelPath, string variant)
        {
            lock (_lock)
            {
                (string ModelPath, string Variant) key = (SafeFullPath(modelPath), variant);
                if (!_sessions.TryGetValue(key, out InferenceSession? session))
                {
                    session = new InferenceSession(modelPath);
                    _sessions[key] = session;
                }

                // Only variant-keyed sessions live in the upscale namespace the resident list
                // reports: the single-session path's default session is not an upscale-namespace
                // cache entry, so reporting it would let a capacity-1 engine "evict" it.
                if (!string.IsNullOrEmpty(variant) && !_residents.Contains(key))
                {
                    _residents.Add(key);
                }

                return session;
            }
        }

        public SessionLease AcquireSession(string modelPath, string? variant = null)
        {
            lock (_lock)
            {
                string keyVariant = variant ?? string.Empty;
                (string ModelPath, string Variant) key = (SafeFullPath(modelPath), keyVariant);
                bool created = !_sessions.TryGetValue(key, out InferenceSession? session);
                if (created)
                {
                    session = new InferenceSession(modelPath);
                    _sessions[key] = session!;
                }

                if (!string.IsNullOrEmpty(keyVariant) && !_residents.Contains(key))
                {
                    _residents.Add(key);
                }

                return new SessionLease(session!, created, static () => { });
            }
        }

        public InferenceSession CreateSession(string modelPath) => new(modelPath);

        public void InvalidateSession(string modelPath)
        {
            lock (_lock)
            {
                InvalidateCalls++;
                DisposeAllLocked();
            }
        }

        public void InvalidateAllSessions()
        {
            lock (_lock)
            {
                DisposeAllLocked();
            }
        }

        public void ReleaseCachedSessions()
        {
            lock (_lock)
            {
                ReleaseCalls++;
                DisposeAllLocked();
            }
        }

        public int EvictIdleUpscaleSessions(
            int maxToEvict,
            int keepAtLeast,
            string? protectModelPath = null,
            string? protectVariant = null
        )
        {
            lock (_lock)
            {
                Events?.Add("evict");
                int requested = EvictionResults.Count > 0 ? EvictionResults.Dequeue() : 0;
                int returned = 0;
                if (requested > 0)
                {
                    string? protectedPath = string.IsNullOrWhiteSpace(protectModelPath)
                        ? null
                        : SafeFullPath(protectModelPath!);
                    string protectedKeyVariant = protectVariant ?? string.Empty;
                    int canRemove = Math.Max(0, _residents.Count - keepAtLeast);
                    int toRemove = Math.Min(Math.Min(requested, maxToEvict), canRemove);
                    for (int i = 0; i < _residents.Count && returned < toRemove; )
                    {
                        (string ModelPath, string Variant) entry = _residents[i];
                        bool isProtected =
                            protectedPath is not null
                            && string.Equals(
                                entry.ModelPath,
                                protectedPath,
                                StringComparison.Ordinal
                            )
                            && string.Equals(
                                entry.Variant,
                                protectedKeyVariant,
                                StringComparison.Ordinal
                            );
                        if (isProtected)
                        {
                            i++;
                            continue;
                        }

                        _residents.RemoveAt(i);
                        if (_sessions.Remove(entry, out InferenceSession? evicted))
                        {
                            evicted.Dispose();
                        }

                        returned++;
                    }
                }

                Evictions.Add(
                    (maxToEvict, keepAtLeast, protectModelPath, protectVariant, returned)
                );
                return returned;
            }
        }

        public IReadOnlyList<(string ModelPath, string Variant)> GetResidentUpscaleSessionVariants()
        {
            lock (_lock)
            {
                Events?.Add("residents");
                return [.. _residents];
            }
        }

        public GpuBackend GetEffectiveBackend() => Backend;

        public int GetEffectiveSessionCapacity() => Capacity;

        public IDisposable EnterInferenceScope() => NoOpScope.Instance;

        public void Dispose()
        {
            lock (_lock)
            {
                DisposeAllLocked();
            }
        }

        private void DisposeAllLocked()
        {
            foreach (InferenceSession session in _sessions.Values)
            {
                session.Dispose();
            }

            _sessions.Clear();
            _residents.Clear();
        }

        private static string SafeFullPath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        private sealed class NoOpScope : IDisposable
        {
            public static readonly NoOpScope Instance = new();

            public void Dispose() { }
        }
    }

    private sealed class EvictionSeamEngine(
        IOnnxSessionFactory sessionFactory,
        IOptions<UpscalerConfig> config,
        IDeviceMemoryCalibrator calibrator,
        ILogger<OnnxUpscaleEngine> logger
    ) : OnnxUpscaleEngine(sessionFactory, config, calibrator, logger)
    {
        public List<string> Events { get; } = [];

        public List<(
            long Budget,
            bool GpuActive,
            long OutputPixels,
            bool WholePage,
            long Result
        )> Reservations { get; } = [];

        public List<OnnxTiler.TileSplit> GpuSplits { get; } = [];

        public List<OnnxTiler.TileSplit> CpuSplits { get; } = [];

        public Queue<(bool Success, long Free)> NvmlFree { get; } = new();

        public (bool Success, long Free) DefaultNvmlFree { get; set; } = (true, HighFree);

        public int NvmlReads { get; private set; }

        public int GpuCalls { get; private set; }

        public int CpuTilerCalls { get; private set; }

        public int AutoBudgetCalls { get; private set; }

        public Func<
            int,
            (byte[] Bytes, bool PreEncoded, AvifGpuStats Stats)
        >? GpuResponse { get; set; }

        public Func<long, bool, bool, long>? ReservationResponse { get; set; }

        protected internal override long ApplyGpuAvifReservation(
            long budget,
            bool gpuActive,
            long outputPixels,
            bool wholePage
        )
        {
            long result = ReservationResponse is not null
                ? ReservationResponse(budget, gpuActive, wholePage)
                : base.ApplyGpuAvifReservation(budget, gpuActive, outputPixels, wholePage);
            Reservations.Add((budget, gpuActive, outputPixels, wholePage, result));
            return result;
        }

        protected internal override bool TryReadNvmlFreeBytes(int deviceId, out long freeBytes)
        {
            NvmlReads++;
            Events.Add("nvml");
            if (NvmlFree.Count > 0)
            {
                (bool success, long free) = NvmlFree.Dequeue();
                freeBytes = free;
                return success;
            }

            freeBytes = DefaultNvmlFree.Free;
            return DefaultNvmlFree.Success;
        }

        protected internal override long ReadAutoVramBudget(int deviceId, long ownSessionBytes)
        {
            AutoBudgetCalls++;
            return FixedBudget;
        }

        protected internal override (long VramUsed, long GttUsed) ReadDeviceMemoryUsage(
            int deviceId
        )
        {
            Events.Add("device");
            return (0, 0);
        }

        protected internal override long? ReadProcessMemoryBytes(int deviceId)
        {
            Events.Add("process");
            return null;
        }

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
            Events.Add("gpu");
            return GpuResponse is not null
                ? GpuResponse(call)
                : (FakeAvifBytes, true, new AvifGpuStats(1, 1, 1, 1));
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
            CpuSplits.Add(split);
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

    /// <summary>
    /// Builds a real <see cref="OnnxRuntimeException"/> for a device/driver fault, whose type and
    /// message classification is code-driven rather than substitutable. The constructor and error
    /// code enum are internal to ONNX Runtime, so reflection is the only way to construct one
    /// without provoking a live provider failure.
    /// </summary>
    private static OnnxRuntimeException OnnxFailure(string errorCode, string message)
    {
        ConstructorInfo ctor = typeof(OnnxRuntimeException)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single();
        object code = Enum.Parse(ctor.GetParameters()[0].ParameterType, errorCode);
        return (OnnxRuntimeException)ctor.Invoke([code, message]);
    }

    private sealed class FakeProbeBackend(bool available) : IAvifGpuBackend
    {
        public AvifGpuProbeResult Probe(int deviceId) =>
            new(available, available ? null : "the fake probe said no");

        public IAvifGpuAccumulator CreateAccumulator(AvifGpuAccDescriptor descriptor) =>
            throw new InvalidOperationException(
                "the engine tests answer the GPU seam themselves; the accumulator is never reached"
            );
    }

    private sealed class RecordingLogger : ILogger<OnnxUpscaleEngine>
    {
        public List<string> Warnings { get; } = [];

        public List<string> Debugs { get; } = [];

        public List<string> Infos { get; } = [];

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
            else if (logLevel == LogLevel.Information)
            {
                Infos.Add(message);
            }
        }
    }
}
