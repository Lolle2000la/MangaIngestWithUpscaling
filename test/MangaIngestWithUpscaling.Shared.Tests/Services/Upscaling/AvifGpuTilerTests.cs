using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.AvifGpu;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.ML.OnnxRuntime;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
/// The GPU AVIF tile loop against a fake native backend: the tile geometry it hands the accumulator
/// (the CPU tiler's job math, duplicated), the encode arguments, the fallback matrix and the
/// disposal discipline. The inference itself is a recorded seam — no GPU, no native library.
/// </summary>
public class AvifGpuTilerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly InferenceSession _session;

    public AvifGpuTilerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"avifgpu_tiler_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        // fp32: the metadata the loop reads (input/output element types, the names) is what the
        // loop consumes; the fake tile run never executes the graph.
        _session = new InferenceSession(
            TinyOnnxModel.WriteNearestUpscaler(_tempDir, 2, fp16: false)
        );
    }

    public void Dispose()
    {
        AvifGpuNative.BackendOverride.Value = null;
        try
        {
            _session.Dispose();
        }
        catch { }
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
    public void SingleTileJobsCoverThePageWithNoPads()
    {
        List<AvifGpuTileJob> jobs = AvifGpuTiler.BuildTileJobs(
            100,
            80,
            OnnxTiler.TileSplit.For(100, 80, 0)
        );

        AvifGpuTileJob job = Assert.Single(jobs);
        Assert.Equal(100, job.TileW);
        Assert.Equal(80, job.TileH);
        Assert.Equal(0, job.PadLeft);
        Assert.Equal(0, job.PadRight);
        Assert.Equal(0, job.PadTop);
        Assert.Equal(0, job.PadBottom);
        Assert.Equal(100, job.PaddedW);
        Assert.Equal(80, job.PaddedH);
        Assert.Equal(0, job.PaddedX);
        Assert.Equal(0, job.PaddedY);
        Assert.True(job.IsLastInRow);
    }

    [Fact]
    public void TwoByOneGridPadsTheInteriorEdgeOnly()
    {
        // A 100x40 page at a 50 px bound splits into 2 columns and 1 row (TileSplit.For derives
        // rows from the same bound), so only the vertical interior edge is padded.
        List<AvifGpuTileJob> jobs = AvifGpuTiler.BuildTileJobs(
            100,
            40,
            OnnxTiler.TileSplit.For(100, 40, 50)
        );

        Assert.Equal(2, jobs.Count);

        AvifGpuTileJob first = jobs[0];
        Assert.Equal(50, first.TileW);
        Assert.Equal(40, first.TileH);
        Assert.Equal(0, first.PadLeft);
        Assert.Equal(16, first.PadRight);
        Assert.Equal(0, first.PadTop);
        Assert.Equal(0, first.PadBottom);
        Assert.Equal(66, first.PaddedW);
        Assert.Equal(40, first.PaddedH);
        Assert.Equal(0, first.PaddedX);
        Assert.Equal(0, first.PaddedY);
        Assert.False(first.IsLastInRow);

        AvifGpuTileJob second = jobs[1];
        Assert.Equal(50, second.TileW);
        Assert.Equal(40, second.TileH);
        Assert.Equal(16, second.PadLeft);
        Assert.Equal(0, second.PadRight);
        Assert.Equal(66, second.PaddedW);
        Assert.Equal(40, second.PaddedH);
        Assert.Equal(34, second.PaddedX);
        Assert.Equal(0, second.PaddedY);
        Assert.True(second.IsLastInRow);
    }

    [Fact]
    public void OneByTwoGridPadsTheInteriorEdgeOnly()
    {
        // A 40x100 page at a 50 px bound splits into 1 column and 2 rows.
        List<AvifGpuTileJob> jobs = AvifGpuTiler.BuildTileJobs(
            40,
            100,
            OnnxTiler.TileSplit.For(40, 100, 50)
        );

        Assert.Equal(2, jobs.Count);

        // A single-column grid: every tile ends its row.
        Assert.All(jobs, job => Assert.True(job.IsLastInRow));

        AvifGpuTileJob first = jobs[0];
        Assert.Equal(40, first.TileW);
        Assert.Equal(50, first.TileH);
        Assert.Equal(0, first.PadLeft);
        Assert.Equal(0, first.PadRight);
        Assert.Equal(0, first.PadTop);
        Assert.Equal(16, first.PadBottom);
        Assert.Equal(40, first.PaddedW);
        Assert.Equal(66, first.PaddedH);
        Assert.Equal(0, first.PaddedX);
        Assert.Equal(0, first.PaddedY);

        AvifGpuTileJob second = jobs[1];
        Assert.Equal(40, second.TileW);
        Assert.Equal(50, second.TileH);
        Assert.Equal(0, second.PadLeft);
        Assert.Equal(0, second.PadRight);
        Assert.Equal(16, second.PadTop);
        Assert.Equal(0, second.PadBottom);
        Assert.Equal(40, second.PaddedW);
        Assert.Equal(66, second.PaddedH);
        Assert.Equal(0, second.PaddedX);
        Assert.Equal(34, second.PaddedY);
    }

    [Fact]
    public void TwoByTwoGridPadsEveryInteriorEdge()
    {
        List<AvifGpuTileJob> jobs = AvifGpuTiler.BuildTileJobs(
            100,
            100,
            OnnxTiler.TileSplit.For(100, 100, 50)
        );

        Assert.Equal(4, jobs.Count);

        // Row-major order, as AutoSplit builds them.
        Assert.Equal(
            (0, 16, 0, 16, false),
            (
                jobs[0].PadLeft,
                jobs[0].PadRight,
                jobs[0].PadTop,
                jobs[0].PadBottom,
                jobs[0].IsLastInRow
            )
        );
        Assert.Equal(
            (16, 0, 0, 16, true),
            (
                jobs[1].PadLeft,
                jobs[1].PadRight,
                jobs[1].PadTop,
                jobs[1].PadBottom,
                jobs[1].IsLastInRow
            )
        );
        Assert.Equal(
            (0, 16, 16, 0, false),
            (
                jobs[2].PadLeft,
                jobs[2].PadRight,
                jobs[2].PadTop,
                jobs[2].PadBottom,
                jobs[2].IsLastInRow
            )
        );
        Assert.Equal(
            (16, 0, 16, 0, true),
            (
                jobs[3].PadLeft,
                jobs[3].PadRight,
                jobs[3].PadTop,
                jobs[3].PadBottom,
                jobs[3].IsLastInRow
            )
        );

        Assert.All(jobs, job =>
        {
            Assert.Equal(50, job.TileW);
            Assert.Equal(50, job.TileH);
            Assert.Equal(66, job.PaddedW);
            Assert.Equal(66, job.PaddedH);
        });
        Assert.Equal(0, jobs[0].PaddedX);
        Assert.Equal(34, jobs[1].PaddedX);
        Assert.Equal(0, jobs[0].PaddedY);
        Assert.Equal(34, jobs[2].PaddedY);
    }

    [Fact]
    public void RunGpuHandsTheAccumulatorTheScaledTileGeometryAndTheEncodeSettings()
    {
        FakeAccumulator accumulator = new();
        FakeBackend backend = new(accumulator);
        AvifGpuNative.BackendOverride.Value = backend;
        List<(int OutputTensorH, int OutputTensorW, int DeviceId)> runs = [];
        AvifGpuTileRun tileRun = (_, _, _, h, w, deviceId, _) => runs.Add((h, w, deviceId));

        (byte[] bytes, bool preEncoded, AvifGpuStats stats) = AvifGpuTiler.RunGpu(
            NewRgb(100, 100),
            width: 100,
            height: 100,
            scale: 2,
            session: _session,
            split: OnnxTiler.TileSplit.For(100, 100, 50),
            deviceId: 3,
            encode: new AvifGpuEncodeOptions(Quality: 73, Mono: false, Yuv444: true),
            cancellationToken: TestContext.Current.CancellationToken,
            tileRun: tileRun
        );

        // The descriptor carries the page size, the uniform padded tensor and the model's dtype.
        AvifGpuAccDescriptor descriptor = backend.Descriptors.Single();
        Assert.Equal(200, descriptor.PageWidth);
        Assert.Equal(200, descriptor.PageHeight);
        Assert.Equal(2, descriptor.Scale);
        Assert.Equal(128, descriptor.TensorWidth);
        Assert.Equal(128, descriptor.TensorHeight);
        Assert.Equal(AvifGpuOutputDtype.Float32, descriptor.OutputDtype);
        Assert.Equal(3, descriptor.DeviceId);

        // Every tile ran at the uniform shape, scaled, on the page's device.
        Assert.Equal(4, runs.Count);
        Assert.All(runs, run =>
        {
            Assert.Equal(256, run.OutputTensorH);
            Assert.Equal(256, run.OutputTensorW);
            Assert.Equal(3, run.DeviceId);
        });

        // The accumulator received the output-pixel geometry: the padded tile's extent, the full
        // tensor, the overlap paddings scaled, and the row flags.
        Assert.Equal(4, accumulator.AddTileCalls.Count);
        Assert.Equal(
            new AddTileCall(132, 132, 256, 256, 0, 32, 0, 32, false),
            accumulator.AddTileCalls[0]
        );
        Assert.Equal(
            new AddTileCall(132, 132, 256, 256, 32, 0, 0, 32, true),
            accumulator.AddTileCalls[1]
        );
        Assert.Equal(
            new AddTileCall(132, 132, 256, 256, 0, 32, 32, 0, false),
            accumulator.AddTileCalls[2]
        );
        Assert.Equal(
            new AddTileCall(132, 132, 256, 256, 32, 0, 32, 0, true),
            accumulator.AddTileCalls[3]
        );

        // The encode ran with the page's settings and the automatic palette.
        Assert.Equal(1, accumulator.FinishEncodeCalls);
        Assert.Equal((73, false, true, true), accumulator.LastFinishEncode);
        Assert.True(preEncoded);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, bytes);
        Assert.Equal(1.5, stats.GpuMs);

        Assert.Equal(1, accumulator.DisposeCalls);
    }

    // The production per-tile run binds the model output to the accumulator's device buffer and
    // runs the session for real; the fake accumulator's buffer is no real device pointer, so every
    // RunGpu test injects this no-op instead (otherwise ORT writes inference output to garbage).
    private static readonly AvifGpuTileRun NoopTileRun = (_, _, _, _, _, _, _) => { };

    [Fact]
    public void SingleTileRunsTheWholePageAsOneTile()
    {
        FakeAccumulator accumulator = new();
        FakeBackend backend = new(accumulator);
        AvifGpuNative.BackendOverride.Value = backend;

        AvifGpuTiler.RunGpu(
            NewRgb(100, 80),
            width: 100,
            height: 80,
            scale: 2,
            session: _session,
            split: OnnxTiler.TileSplit.For(100, 80, 0),
            deviceId: 0,
            encode: new AvifGpuEncodeOptions(80, true, true),
            cancellationToken: TestContext.Current.CancellationToken,
            tileRun: NoopTileRun
        );

        // The descriptor carries the page size and the uniform padded shape: a single tile has no
        // neighbour to overlap, so the 100x80 page becomes 128x128 by alignment only.
        AvifGpuAccDescriptor descriptor = Assert.Single(backend.Descriptors);
        Assert.Equal(200, descriptor.PageWidth);
        Assert.Equal(160, descriptor.PageHeight);
        Assert.Equal(128, descriptor.TensorWidth);
        Assert.Equal(128, descriptor.TensorHeight);

        // tile_out is the page itself; the tensor is the uniform padded shape scaled; no pads.
        Assert.Equal(
            new AddTileCall(200, 160, 256, 256, 0, 0, 0, 0, true),
            Assert.Single(accumulator.AddTileCalls)
        );
        Assert.Equal((80, true, true, true), accumulator.LastFinishEncode);
    }

    [Fact]
    public void TwoColumnOneRowGridPinsPerAxisDescriptorAndTileGeometry()
    {
        // 200x100 page at a 100 px bound: two columns, one row, 100x100 tiles. The horizontal axis
        // has one neighbour per tile (100 + 16 -> 128); the vertical axis has none (100 -> 128).
        // The old fixed 2*overlap would have rounded both axes to 192, so the descriptor and tile
        // geometry pin the per-axis padding through the whole GPU path.
        FakeAccumulator accumulator = new();
        FakeBackend backend = new(accumulator);
        AvifGpuNative.BackendOverride.Value = backend;
        List<(int OutputTensorH, int OutputTensorW, int DeviceId)> runs = [];
        AvifGpuTileRun tileRun = (_, _, _, h, w, deviceId, _) => runs.Add((h, w, deviceId));

        AvifGpuTiler.RunGpu(
            NewRgb(200, 100),
            width: 200,
            height: 100,
            scale: 2,
            session: _session,
            split: OnnxTiler.TileSplit.For(200, 100, 100),
            deviceId: 1,
            encode: new AvifGpuEncodeOptions(75, false, true),
            cancellationToken: TestContext.Current.CancellationToken,
            tileRun: tileRun
        );

        AvifGpuAccDescriptor descriptor = Assert.Single(backend.Descriptors);
        Assert.Equal(400, descriptor.PageWidth);
        Assert.Equal(200, descriptor.PageHeight);
        Assert.Equal(128, descriptor.TensorWidth);
        Assert.Equal(128, descriptor.TensorHeight);

        Assert.Equal(2, runs.Count);
        Assert.All(runs, run =>
        {
            Assert.Equal(256, run.OutputTensorH);
            Assert.Equal(256, run.OutputTensorW);
            Assert.Equal(1, run.DeviceId);
        });

        Assert.Equal(
            new[]
            {
                new AddTileCall(232, 200, 256, 256, 0, 32, 0, 0, false),
                new AddTileCall(232, 200, 256, 256, 32, 0, 0, 0, true),
            },
            accumulator.AddTileCalls
        );
    }

    [Fact]
    public void AnEncodeFailureAfterACompletePageFallsBackToTheDownloadedRgb()
    {
        FakeAccumulator accumulator = new()
        {
            FinishEncodeException = new AvifGpuNativeException(
                AvifGpuStatus.Encode,
                "the encoder rejected the page"
            ),
            DownloadResult = [4, 5, 6],
        };
        AvifGpuNative.BackendOverride.Value = new FakeBackend(accumulator);

        (byte[] bytes, bool preEncoded, AvifGpuStats stats) = AvifGpuTiler.RunGpu(
            NewRgb(64, 64),
            width: 64,
            height: 64,
            scale: 2,
            session: _session,
            split: OnnxTiler.TileSplit.For(64, 64, 0),
            deviceId: 0,
            encode: new AvifGpuEncodeOptions(80, false, true),
            cancellationToken: TestContext.Current.CancellationToken,
            tileRun: NoopTileRun
        );

        // The RGB came down and the page is handed over unencoded for the NetVips writer.
        Assert.Equal(new byte[] { 4, 5, 6 }, bytes);
        Assert.False(preEncoded);
        Assert.Equal(0.0, stats.GpuMs);
        Assert.Equal(1, accumulator.DownloadCalls);
        // The accumulator's page is in output pixels (64x64 at scale 2 is a 128x128 page, the
        // size the descriptor sized it with), and the native download contract sizes the host
        // buffer page_width*page_height*3 — so the fallback must ask for the scaled page.
        Assert.Equal((128, 128), accumulator.LastDownloadSize);
        Assert.Equal(1, accumulator.DisposeCalls);
    }

    [Fact]
    public void ACudaEncodeFaultIsNotDowngradedToADownload()
    {
        FakeAccumulator accumulator = new()
        {
            FinishEncodeException = new AvifGpuNativeException(
                AvifGpuStatus.Cuda,
                "the device is gone"
            ),
        };
        AvifGpuNative.BackendOverride.Value = new FakeBackend(accumulator);

        AvifGpuNativeException ex = Assert.Throws<AvifGpuNativeException>(() =>
            AvifGpuTiler.RunGpu(
                NewRgb(64, 64),
                width: 64,
                height: 64,
                scale: 2,
                session: _session,
                split: OnnxTiler.TileSplit.For(64, 64, 0),
                deviceId: 0,
                encode: new AvifGpuEncodeOptions(80, false, true),
                cancellationToken: TestContext.Current.CancellationToken,
                tileRun: NoopTileRun
            )
        );

        Assert.Equal(AvifGpuStatus.Cuda, ex.Status);
        // A sticky CUDA fault surfaces; the page is not silently re-encoded on the CPU here.
        Assert.Equal(0, accumulator.DownloadCalls);
        Assert.Equal(1, accumulator.DisposeCalls);
    }

    [Fact]
    public void ASetupFailureBeforeTheFirstTileIsReportedAsUnavailable()
    {
        FakeAccumulator accumulator = new();
        AvifGpuNative.BackendOverride.Value = new FakeBackend(accumulator);
        AvifGpuTileRun tileRun = (_, _, _, _, _, _, _) =>
            throw new InvalidOperationException("the binding was refused");

        AvifGpuUnavailableException ex = Assert.Throws<AvifGpuUnavailableException>(() =>
            AvifGpuTiler.RunGpu(
                NewRgb(100, 100),
                width: 100,
                height: 100,
                scale: 2,
                session: _session,
                split: OnnxTiler.TileSplit.For(100, 100, 50),
                deviceId: 0,
                encode: new AvifGpuEncodeOptions(80, false, true),
                cancellationToken: TestContext.Current.CancellationToken,
                tileRun: tileRun
            )
        );

        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Empty(accumulator.AddTileCalls);
        Assert.Equal(1, accumulator.DisposeCalls);
    }

    [Fact]
    public void ASetupFailureAfterTheFirstTilePropagatesAsItIs()
    {
        FakeAccumulator accumulator = new();
        AvifGpuNative.BackendOverride.Value = new FakeBackend(accumulator);
        int calls = 0;
        AvifGpuTileRun tileRun = (_, _, _, _, _, _, _) =>
        {
            if (++calls == 2)
            {
                throw new InvalidOperationException("the second tile was refused");
            }
        };

        // Tile two fails: a complete-tile pipeline has run, so this is no longer a "setup" failure —
        // it propagates and the engine's generic catch classifies it.
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            AvifGpuTiler.RunGpu(
                NewRgb(100, 100),
                width: 100,
                height: 100,
                scale: 2,
                session: _session,
                split: OnnxTiler.TileSplit.For(100, 100, 50),
                deviceId: 0,
                encode: new AvifGpuEncodeOptions(80, false, true),
                cancellationToken: TestContext.Current.CancellationToken,
                tileRun: tileRun
            )
        );

        Assert.Contains("second tile", ex.Message, StringComparison.Ordinal);
        Assert.Single(accumulator.AddTileCalls);
        Assert.Equal(1, accumulator.DisposeCalls);
    }

    [Fact]
    public void AnOutOfMemoryOnTheFirstTileReachesTheDescentUnwrapped()
    {
        FakeAccumulator accumulator = new();
        AvifGpuNative.BackendOverride.Value = new FakeBackend(accumulator);
        AvifGpuTileRun tileRun = (_, _, _, _, _, _, _) =>
            throw new OutOfMemoryException("the device is full");

        // The halve-and-retry descent must see an OutOfMemoryException, not a wrapped capability
        // gap, or the page would be retried on the CPU tiler at the same grid size.
        OutOfMemoryException ex = Assert.Throws<OutOfMemoryException>(() =>
            AvifGpuTiler.RunGpu(
                NewRgb(100, 100),
                width: 100,
                height: 100,
                scale: 2,
                session: _session,
                split: OnnxTiler.TileSplit.For(100, 100, 50),
                deviceId: 0,
                encode: new AvifGpuEncodeOptions(80, false, true),
                cancellationToken: TestContext.Current.CancellationToken,
                tileRun: tileRun
            )
        );

        Assert.Contains("device is full", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, accumulator.DisposeCalls);
    }

    [Fact]
    public void ANonFiniteEncodeIsAModelFaultAndPropagates()
    {
        FakeAccumulator accumulator = new()
        {
            FinishEncodeException = new NonFiniteModelOutputException("the page went NaN"),
        };
        AvifGpuNative.BackendOverride.Value = new FakeBackend(accumulator);

        NonFiniteModelOutputException ex = Assert.Throws<NonFiniteModelOutputException>(() =>
            AvifGpuTiler.RunGpu(
                NewRgb(64, 64),
                width: 64,
                height: 64,
                scale: 2,
                session: _session,
                split: OnnxTiler.TileSplit.For(64, 64, 0),
                deviceId: 0,
                encode: new AvifGpuEncodeOptions(80, false, true),
                cancellationToken: TestContext.Current.CancellationToken,
                tileRun: NoopTileRun
            )
        );

        Assert.Contains("NaN", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, accumulator.DownloadCalls);
        Assert.Equal(1, accumulator.DisposeCalls);
    }

    [Fact]
    public void AnOutOfMemoryWhileCompositingATileReachesTheDescentUnwrapped()
    {
        FakeAccumulator accumulator = new()
        {
            AddTileThrowAt = 2,
            AddTileException = new OutOfMemoryException("the scratch did not fit"),
        };
        AvifGpuNative.BackendOverride.Value = new FakeBackend(accumulator);

        OutOfMemoryException ex = Assert.Throws<OutOfMemoryException>(() =>
            AvifGpuTiler.RunGpu(
                NewRgb(100, 100),
                width: 100,
                height: 100,
                scale: 2,
                session: _session,
                split: OnnxTiler.TileSplit.For(100, 100, 50),
                deviceId: 0,
                encode: new AvifGpuEncodeOptions(80, false, true),
                cancellationToken: TestContext.Current.CancellationToken,
                tileRun: NoopTileRun
            )
        );

        Assert.Contains("scratch", ex.Message, StringComparison.Ordinal);
        Assert.Single(accumulator.AddTileCalls);
        Assert.Equal(1, accumulator.DisposeCalls);
    }

    [Fact]
    public void ACancellationBeforeTheFirstTileStopsTheLoop()
    {
        FakeAccumulator accumulator = new();
        AvifGpuNative.BackendOverride.Value = new FakeBackend(accumulator);
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            AvifGpuTiler.RunGpu(
                NewRgb(64, 64),
                width: 64,
                height: 64,
                scale: 2,
                session: _session,
                split: OnnxTiler.TileSplit.For(64, 64, 0),
                deviceId: 0,
                encode: new AvifGpuEncodeOptions(80, false, true),
                cancellationToken: cancelled.Token,
                tileRun: NoopTileRun
            )
        );

        Assert.Empty(accumulator.AddTileCalls);
        Assert.Equal(1, accumulator.DisposeCalls);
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

    private sealed record AddTileCall(
        int TileOutW,
        int TileOutH,
        int TensorOutW,
        int TensorOutH,
        int PadLeft,
        int PadRight,
        int PadTop,
        int PadBottom,
        bool IsLastInRow
    );

    private sealed class FakeAccumulator : IAvifGpuAccumulator
    {
        public List<AddTileCall> AddTileCalls { get; } = [];
        public int AddTileThrowAt { get; init; } = -1;
        public Exception? AddTileException { get; init; }
        public int FinishEncodeCalls { get; private set; }
        public (int Quality, bool Mono, bool Yuv444, bool Palette)? LastFinishEncode
        {
            get;
            private set;
        }
        public Exception? FinishEncodeException { get; init; }
        public byte[] FinishEncodeResult { get; init; } = [9, 8, 7, 6];
        public int DownloadCalls { get; private set; }
        public (int Width, int Height)? LastDownloadSize { get; private set; }
        public Exception? DownloadException { get; init; }
        public byte[] DownloadResult { get; init; } = [1, 2, 3];
        public int DisposeCalls { get; private set; }

        public IntPtr OutputBuffer { get; } = new IntPtr(0xABCDEF00);

        public void AddTile(
            int tileOutW,
            int tileOutH,
            int tensorOutW,
            int tensorOutH,
            int padLeft,
            int padRight,
            int padTop,
            int padBottom,
            bool isLastInRow,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A failed call is not recorded: the throw happens before the append, so a recording of
            // N calls means N composites actually succeeded.
            if (AddTileCalls.Count + 1 == AddTileThrowAt)
            {
                throw AddTileException ?? new InvalidOperationException("add_tile failed");
            }
            AddTileCalls.Add(
                new AddTileCall(
                    tileOutW,
                    tileOutH,
                    tensorOutW,
                    tensorOutH,
                    padLeft,
                    padRight,
                    padTop,
                    padBottom,
                    isLastInRow
                )
            );
        }

        public byte[] FinishEncode(
            int quality,
            bool mono,
            bool yuv444,
            bool palette,
            out AvifGpuStats stats
        )
        {
            FinishEncodeCalls++;
            LastFinishEncode = (quality, mono, yuv444, palette);
            if (FinishEncodeException is not null)
            {
                throw FinishEncodeException;
            }

            stats = new AvifGpuStats(1.5, 0.25, 4096, 3);
            return FinishEncodeResult;
        }

        public byte[] DownloadRgb(int pageWidth, int pageHeight)
        {
            DownloadCalls++;
            LastDownloadSize = (pageWidth, pageHeight);
            if (DownloadException is not null)
            {
                throw DownloadException;
            }

            return DownloadResult;
        }

        public void Dispose() => DisposeCalls++;
    }

    private sealed class FakeBackend(IAvifGpuAccumulator accumulator) : IAvifGpuBackend
    {
        public List<AvifGpuAccDescriptor> Descriptors { get; } = [];

        public AvifGpuProbeResult Probe(int deviceId) => new(true, null);

        public IAvifGpuAccumulator CreateAccumulator(AvifGpuAccDescriptor descriptor)
        {
            Descriptors.Add(descriptor);
            return accumulator;
        }
    }
}
