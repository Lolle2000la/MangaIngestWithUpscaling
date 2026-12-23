using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.AvifGpu;

/// <summary>
/// One tile's geometry for the GPU accumulator path — the same fields <c>OnnxTiler.AutoSplit</c>
/// computes for its <c>TileJob</c>, duplicated here (not shared) so the CPU tiler's reference
/// geometry stays untouched. The values are in source pixels; the tiler scales them where the native
/// contract wants output pixels.
/// </summary>
internal readonly record struct AvifGpuTileJob(
    int TileW,
    int TileH,
    int PadLeft,
    int PadRight,
    int PadTop,
    int PadBottom,
    int PaddedW,
    int PaddedH,
    int PaddedX,
    int PaddedY,
    bool IsLastInRow
);

/// <summary>The encode settings one page's GPU AVIF encode runs with.</summary>
/// <param name="Quality">AVIF quality (the configured page quality, default 80 like the NetVips writer).</param>
/// <param name="Mono">True for a grayscale page: the encoder writes YUV400 whatever the chroma says.</param>
/// <param name="Yuv444">True for 4:4:4 chroma on a colour page (Auto and Yuv444 resolve to true).</param>
public readonly record struct AvifGpuEncodeOptions(int Quality, bool Mono, bool Yuv444);

/// <summary>
/// Runs one tile's inference with the model output bound to the accumulator's device buffer. The
/// production implementation builds the ORT V2 IoBinding; the geometry tests substitute a recorder so
/// the tile loop can be asserted without a GPU or a native session.
/// </summary>
internal delegate void AvifGpuTileRun(
    InferenceSession session,
    NamedOnnxValue input,
    IntPtr deviceOutputBuffer,
    int outputTensorH,
    int outputTensorW,
    int deviceId,
    CancellationToken cancellationToken
);

/// <summary>
/// The GPU AVIF tile loop: the CPU tiler's geometry and input preparation, but the inference output is
/// bound straight into the native accumulator's device buffer and the page is encoded on the GPU.
/// <para>
/// The tile jobs duplicate <c>OnnxTiler.AutoSplit</c>'s job math exactly (same split, same overlap,
/// same uniform tensor shape) so a page produces the same tiles on either path; the CPU tiler stays the
/// reference and the fallback. Tiles run sequentially — the accumulator composites each tile into the
/// page buffer before the next inference overwrites the scratch region — and the whole loop runs on the
/// caller's thread, which the engine pins to the single inference thread (the CUDA provider keeps a
/// per-thread context).
/// </para>
/// </summary>
internal static class AvifGpuTiler
{
    // The upscaler model contract's tensor names, same values OnnxTiler binds (it keeps its own
    // private copies; duplicating the two literals here keeps the CPU tiler untouched).
    private const string ModelInputName = "input";
    private const string ModelOutputName = "output";

    /// <summary>
    /// The tile jobs for <paramref name="split"/> over a <paramref name="width"/>x<paramref name="height"/>
    /// page, with the same overlap <c>AutoSplit</c> runs with. A single-tile split produces one job with
    /// every padding zero and <see cref="AvifGpuTileJob.IsLastInRow"/> true — the page itself.
    /// </summary>
    internal static List<AvifGpuTileJob> BuildTileJobs(
        int width,
        int height,
        OnnxTiler.TileSplit split,
        int overlap = OnnxTiler.DefaultTilePad
    )
    {
        int tileCountX = split.Columns;
        int tileCountY = split.Rows;
        int tileSizeX = split.TileWidth;
        int tileSizeY = split.TileHeight;

        if (tileCountX <= 1 && tileCountY <= 1)
        {
            return
            [
                new AvifGpuTileJob(
                    TileW: width,
                    TileH: height,
                    PadLeft: 0,
                    PadRight: 0,
                    PadTop: 0,
                    PadBottom: 0,
                    PaddedW: width,
                    PaddedH: height,
                    PaddedX: 0,
                    PaddedY: 0,
                    IsLastInRow: true
                ),
            ];
        }

        var tileJobs = new List<AvifGpuTileJob>(tileCountX * tileCountY);
        for (int y = 0; y < tileCountY; y++)
        {
            int tileY = y * tileSizeY;
            int tileH = Math.Min(tileSizeY, height - tileY);
            int padTop = Math.Min(tileY, overlap);
            int padBottom = Math.Min(height - (tileY + tileH), overlap);
            int paddedH = tileH + padTop + padBottom;

            for (int x = 0; x < tileCountX; x++)
            {
                int tileX = x * tileSizeX;
                int tileW = Math.Min(tileSizeX, width - tileX);
                int padLeft = Math.Min(tileX, overlap);
                int padRight = Math.Min(width - (tileX + tileW), overlap);
                int paddedW = tileW + padLeft + padRight;

                int paddedX = tileX - padLeft;
                int paddedY = tileY - padTop;

                tileJobs.Add(
                    new AvifGpuTileJob(
                        TileW: tileW,
                        TileH: tileH,
                        PadLeft: padLeft,
                        PadRight: padRight,
                        PadTop: padTop,
                        PadBottom: padBottom,
                        PaddedW: paddedW,
                        PaddedH: paddedH,
                        PaddedX: paddedX,
                        PaddedY: paddedY,
                        IsLastInRow: x == tileCountX - 1
                    )
                );
            }
        }

        return tileJobs;
    }

    /// <summary>
    /// Upscales one page on the GPU: accumulates every tile's inference output into the native
    /// accumulator's device buffer, then encodes the page to AVIF there.
    /// </summary>
    /// <returns>
    /// The finished AVIF bytes with <c>PreEncoded</c> true, or — when the encode failed after a complete
    /// page — the accumulated RGB with <c>PreEncoded</c> false so the NetVips writer can encode it.
    /// </returns>
    /// <remarks>
    /// Failure semantics (the engine's recovery classes hang off these):
    /// <list type="bullet">
    /// <item><description>
    /// A setup failure before the first tile (no binding, no accumulator output) surfaces as
    /// <see cref="AvifGpuUnavailableException"/> and the engine retries the whole page on the CPU tiler.
    /// </description></item>
    /// <item><description>
    /// An out-of-memory at any stage propagates as <see cref="OutOfMemoryException"/> into the engine's
    /// halve-and-retry descent; a non-finite result propagates as
    /// <see cref="NonFiniteModelOutputException"/> (a model fault); a CUDA fault propagates as
    /// <see cref="AvifGpuNativeException"/> with <see cref="AvifGpuStatus.Cuda"/> and the engine
    /// disables the GPU path process-wide.
    /// </description></item>
    /// <item><description>
    /// An encode failure that is not CUDA (the accumulator holds a complete page) downloads the RGB and
    /// returns it unencoded rather than failing the page.
    /// </description></item>
    /// </list>
    /// </remarks>
    internal static (byte[] Bytes, bool PreEncoded, AvifGpuStats Stats) RunGpu(
        byte[] rgbBytes,
        int width,
        int height,
        int scale,
        InferenceSession session,
        OnnxTiler.TileSplit split,
        int deviceId,
        AvifGpuEncodeOptions encode,
        CancellationToken cancellationToken,
        AvifGpuTileRun? tileRun = null
    )
    {
        ArgumentNullException.ThrowIfNull(rgbBytes);
        tileRun ??= RunTileWithOrtBinding;

        IAvifGpuBackend backend = AvifGpuNative.ResolveBackend();
        (int uniformWidth, int uniformHeight) = OnnxTiler.UniformTileTensorShape(
            split,
            width,
            height,
            OnnxTiler.DefaultTilePad
        );

        AvifGpuOutputDtype outputDtype =
            RequireOutputElementType(session) == TensorElementType.Float16
                ? AvifGpuOutputDtype.Float16
                : AvifGpuOutputDtype.Float32;

        var descriptor = new AvifGpuAccDescriptor(
            PageWidth: width * scale,
            PageHeight: height * scale,
            Scale: scale,
            TensorWidth: uniformWidth,
            TensorHeight: uniformHeight,
            OutputDtype: outputDtype,
            DeviceId: deviceId
        );

        IAvifGpuAccumulator accumulator = backend.CreateAccumulator(descriptor);
        try
        {
            List<AvifGpuTileJob> tileJobs = BuildTileJobs(width, height, split);
            Type inputElementType = RequireInputElementType(session);
            IntPtr outputBuffer = accumulator.OutputBuffer;
            int tilesCompleted = 0;

            foreach (AvifGpuTileJob job in tileJobs)
            {
                cancellationToken.ThrowIfCancellationRequested();

                byte[] crop = OnnxTiler.ExtractCrop(
                    rgbBytes,
                    width,
                    job.PaddedX,
                    job.PaddedY,
                    job.PaddedW,
                    job.PaddedH
                );
                (NamedOnnxValue input, int effPaddedW, int effPaddedH) =
                    OnnxTiler.PrepareInputTensor(
                        crop,
                        job.PaddedW,
                        job.PaddedH,
                        uniformWidth,
                        uniformHeight,
                        inputElementType,
                        cancellationToken
                    );

                // NamedOnnxValue carries a managed DenseTensor and holds no native handle, so there
                // is nothing to dispose here; the binding below copies the tensor's data into a
                // pinned array for the duration of the run.
                try
                {
                    tileRun(
                        session,
                        input,
                        outputBuffer,
                        effPaddedH * scale,
                        effPaddedW * scale,
                        deviceId,
                        cancellationToken
                    );
                }
                catch (Exception ex)
                    when (tilesCompleted == 0
                        && ex is not OperationCanceledException
                        && !OnnxTiler.IsMemoryException(ex)
                    )
                {
                    // Before the first tile completes there is nothing to recover page-side: a
                    // binding the provider refuses, a shape it cannot build. Report the GPU path as
                    // unavailable and let the engine retry the whole page on the CPU tiler. A memory
                    // failure is deliberately not wrapped here — it belongs to the descent, which
                    // halves the grid on the engine's side.
                    throw new AvifGpuUnavailableException(
                        "The GPU AVIF path could not be set up before the first tile; the page will be upscaled on the CPU tiler instead.",
                        ex
                    );
                }

                // Output-pixel geometry, per the native contract: the padded tile's extent inside the
                // tensor, the full model output tensor, and the overlap paddings — all scaled.
                accumulator.AddTile(
                    tileOutW: job.PaddedW * scale,
                    tileOutH: job.PaddedH * scale,
                    tensorOutW: effPaddedW * scale,
                    tensorOutH: effPaddedH * scale,
                    padLeft: job.PadLeft * scale,
                    padRight: job.PadRight * scale,
                    padTop: job.PadTop * scale,
                    padBottom: job.PadBottom * scale,
                    isLastInRow: job.IsLastInRow,
                    cancellationToken
                );
                tilesCompleted++;
            }

            try
            {
                byte[] avif = accumulator.FinishEncode(
                    encode.Quality,
                    encode.Mono,
                    encode.Yuv444,
                    palette: true,
                    out AvifGpuStats stats
                );
                return (avif, true, stats);
            }
            catch (AvifGpuNativeException ex) when (ex.Status != AvifGpuStatus.Cuda)
            {
                // The encode failed after a complete page was accumulated: the pixels are on the
                // device and healthy enough to download. Hand them to the NetVips writer instead of
                // failing the page. A CUDA fault is not downgraded — it is sticky, and the engine
                // disables the GPU path and surfaces it.
                //
                // The accumulator's page is in OUTPUT pixels (the descriptor above sizes it
                // width*scale by height*scale), and the native download contract sizes the host
                // buffer page_width*page_height*3 — so the fallback downloads the scaled page, not
                // the source. The long computation guards the int cast: a page whose scaled side
                // exceeds the maximum array dimension cannot be described by the download at all.
                long pageWidth = (long)width * scale;
                long pageHeight = (long)height * scale;
                if (pageWidth > int.MaxValue || pageHeight > int.MaxValue)
                {
                    throw new InvalidOperationException(
                        $"The GPU page is {pageWidth}x{pageHeight} px, which exceeds the maximum dimension the "
                            + "encode-failure RGB download can describe."
                    );
                }

                byte[] rgb = accumulator.DownloadRgb((int)pageWidth, (int)pageHeight);
                return (rgb, false, default);
            }
        }
        finally
        {
            // Deterministic on every path: success, the download fallback, and every exception the
            // descent or the candidate ladder goes on to handle.
            accumulator.Dispose();
        }
    }

    /// <summary>
    /// The production per-tile run: wraps the host input tensor and the accumulator's device output
    /// buffer in ORT values, binds them (ORT V2 IoBinding — the legacy <c>IOBinding</c> API rejects a
    /// device memory info) and runs the session with the binding.
    /// </summary>
    private static void RunTileWithOrtBinding(
        InferenceSession session,
        NamedOnnxValue input,
        IntPtr deviceOutputBuffer,
        int outputTensorH,
        int outputTensorW,
        int deviceId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The 7-argument OrtMemoryInfo is the only constructor that accepts a device id: the legacy
        // 4-argument form throws "Specified device is not supported" for a CUDA device (measured).
        // Both are native handles: they are disposed with the tile's run and stay alive through
        // RunWithBinding (which completes synchronously inside RunBinding, before either dispose).
        using OrtMemoryInfo cpuMemory = new(
            "Cpu",
            OrtMemoryInfoDeviceType.CPU,
            0,
            0,
            OrtDeviceMemoryType.DEFAULT,
            0,
            OrtAllocatorType.DeviceAllocator
        );
        using OrtMemoryInfo cudaMemory = new(
            "cuda",
            OrtMemoryInfoDeviceType.GPU,
            OnnxTiler.NvidiaVendorId,
            deviceId,
            OrtDeviceMemoryType.DEFAULT,
            0,
            OrtAllocatorType.DeviceAllocator
        );

        TensorElementType inputElement;
        int[] inputShape;
        if (input.Value is DenseTensor<Float16> halfInput)
        {
            inputElement = TensorElementType.Float16;
            inputShape = halfInput.Dimensions.ToArray();
        }
        else if (input.Value is DenseTensor<float> floatInput)
        {
            inputElement = TensorElementType.Float;
            inputShape = floatInput.Dimensions.ToArray();
        }
        else
        {
            throw new ModelContractMismatchException(
                $"The model's input tensor is {input.Value?.GetType().Name}; only float32 and float16 inputs are supported."
            );
        }

        TensorElementType outputElement = RequireOutputElementType(session);

        // The binding reads the host tensor synchronously during the run, so the data is copied into
        // a pinned array for the duration of the binding (the DenseTensor's own buffer is a Memory<T>
        // the GC is free to move).
        if (inputElement == TensorElementType.Float16)
        {
            ReadOnlySpan<Float16> source = ((DenseTensor<Float16>)input.Value).Buffer.Span;
            Float16[] pinnedData = new Float16[source.Length];
            source.CopyTo(pinnedData);
            RunBinding(
                session,
                inputElement,
                inputShape,
                pinnedData,
                (long)pinnedData.Length * 2,
                cpuMemory,
                cudaMemory,
                deviceOutputBuffer,
                outputTensorH,
                outputTensorW,
                outputElement
            );
        }
        else
        {
            ReadOnlySpan<float> source = ((DenseTensor<float>)input.Value).Buffer.Span;
            float[] pinnedData = new float[source.Length];
            source.CopyTo(pinnedData);
            RunBinding(
                session,
                inputElement,
                inputShape,
                pinnedData,
                (long)pinnedData.Length * 4,
                cpuMemory,
                cudaMemory,
                deviceOutputBuffer,
                outputTensorH,
                outputTensorW,
                outputElement
            );
        }
    }

    private static void RunBinding(
        InferenceSession session,
        TensorElementType inputElement,
        int[] inputShape,
        object pinnedData,
        long inputBytes,
        OrtMemoryInfo cpuMemory,
        OrtMemoryInfo cudaMemory,
        IntPtr deviceOutputBuffer,
        int outputTensorH,
        int outputTensorW,
        TensorElementType outputElement
    )
    {
        GCHandle handle = GCHandle.Alloc(pinnedData, GCHandleType.Pinned);
        try
        {
            long[] ortInputShape = Array.ConvertAll(inputShape, d => (long)d);
            using OrtValue input = OrtValue.CreateTensorValueWithData(
                cpuMemory,
                inputElement,
                ortInputShape,
                handle.AddrOfPinnedObject(),
                inputBytes
            );

            long[] outputShape = [1, 3, outputTensorH, outputTensorW];
            long outputElementSize = outputElement == TensorElementType.Float16 ? 2 : 4;
            long outputBytes = 3L * outputTensorH * outputTensorW * outputElementSize;
            // The output tensor wraps the accumulator's device buffer: ORT writes inference output
            // straight into device memory. The buffer is owned by the native accumulator, not by this
            // OrtValue, so releasing the value here does not free it.
            using OrtValue output = OrtValue.CreateTensorValueWithData(
                cudaMemory,
                outputElement,
                outputShape,
                deviceOutputBuffer,
                outputBytes
            );

            using OrtIoBinding binding = session.CreateIoBinding();
            binding.BindInput(ModelInputName, input);
            binding.BindOutput(ModelOutputName, output);

            // RunOptions is a native handle too: disposed with the run, which completes
            // synchronously before the dispose. The disposal order of the surrounding usings is
            // binding, output, input — every one of them after RunWithBinding has returned, and
            // the output value wraps the accumulator's device buffer (owned by the accumulator,
            // not by this value), so releasing the values cannot free memory the run wrote into.
            using RunOptions runOptions = new();
            session.RunWithBinding(runOptions, binding);
        }
        finally
        {
            handle.Free();
        }
    }

    private static Type RequireInputElementType(InferenceSession session)
    {
        if (!session.InputMetadata.TryGetValue(ModelInputName, out NodeMetadata? metadata))
        {
            throw new ModelContractMismatchException(
                $"Model has no input named '{ModelInputName}'; its inputs are "
                    + $"{string.Join(", ", session.InputMetadata.Keys)}. The upscaler requires a model whose input is named 'input'."
            );
        }

        return metadata.ElementType;
    }

    private static TensorElementType RequireOutputElementType(InferenceSession session)
    {
        if (!session.OutputMetadata.TryGetValue(ModelOutputName, out NodeMetadata? metadata))
        {
            throw new ModelContractMismatchException(
                $"Model has no output named '{ModelOutputName}'; its outputs are "
                    + $"{string.Join(", ", session.OutputMetadata.Keys)}. The upscaler requires a model whose output is named 'output'."
            );
        }

        return metadata.ElementDataType is TensorElementType.Float or TensorElementType.Float16
            ? metadata.ElementDataType
            : throw new ModelContractMismatchException(
                $"The model's output tensor is {metadata.ElementDataType}; only float32 and float16 outputs are supported."
            );
    }
}
