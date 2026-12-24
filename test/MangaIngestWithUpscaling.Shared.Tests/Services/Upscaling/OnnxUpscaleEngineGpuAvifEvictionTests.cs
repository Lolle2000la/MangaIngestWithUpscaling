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
        AvifGpuNative.BackendOverride.Value = new FakeProbeBackend(available: true);
        EvictionSessionFactory factory = new();
        factory.SeedResident(_fullModelPath, PlannedWholePageVariant(factory));
        factory.EvictionResults.Enqueue(1);
        EvictionSeamEngine engine = CreateEngine(factory);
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

        Assert.Equal(1, engine.NvmlReads);
        Assert.Empty(factory.Evictions);
        Assert.Equal(1, engine.GpuCalls);
        Assert.True(File.Exists(outputPath));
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

                if (!_residents.Contains(key))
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

                if (!_residents.Contains(key))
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
