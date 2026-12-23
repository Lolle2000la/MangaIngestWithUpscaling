using System.Runtime.InteropServices;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.AvifGpu;

/// <summary>
/// The seam between the managed GPU AVIF path and the native <c>avifgpu</c> accumulator. The
/// production implementation P/Invokes into <c>libavifgpu</c>; the unit tests substitute a fake that
/// records the geometry the tiler hands it. Keeping the accumulator behind this interface is what lets
/// the tile loop, the encode-failure fallback and the disposal discipline be tested without the native
/// library or a GPU.
/// </summary>
internal interface IAvifGpuAccumulator : IDisposable
{
    /// <summary>
    /// The device pointer the native accumulator exposes for the model's output tensor
    /// (<c>avifgpu_acc_output_buffer</c>): a scratch region of
    /// <c>[1, 3, tensorHeight * scale, tensorWidth * scale] * elementSize</c> bytes, where
    /// <c>tensorWidth/tensorHeight</c> is the uniform padded tensor every tile is inferred at.
    /// ONNX Runtime binds the model's output to a tensor wrapping this pointer, so inference writes
    /// straight into device memory and <see cref="AddTile"/> composites it into the page buffer.
    /// </summary>
    IntPtr OutputBuffer { get; }

    /// <summary>
    /// Composites one inferred tile into the page buffer. All lengths are in output (scaled) pixels:
    /// <paramref name="tileOutW"/>x<paramref name="tileOutH"/> is the padded tile's extent inside the
    /// tensor (the crop the model saw, at the tensor's top-left),
    /// <paramref name="tensorOutW"/>x<paramref name="tensorOutH"/> is the full model output tensor,
    /// the <c>pad*</c> arguments are the tile's overlap paddings, and <paramref name="isLastInRow"/>
    /// marks the tile that ends its row.
    /// </summary>
    void AddTile(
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
    );

    /// <summary>
    /// Encodes the accumulated page and returns the finished AVIF file bytes, with the device figures
    /// the encode reported for debug logging. <paramref name="palette"/> enables the encoder's automatic
    /// palette path (line art). Throws the mapped exception on failure (see
    /// <see cref="AvifGpuStatusMapping"/>).
    /// </summary>
    byte[] FinishEncode(int quality, bool mono, bool yuv444, bool palette, out AvifGpuStats stats);

    /// <summary>
    /// Downloads the accumulated page as interleaved RGB (<c>pageWidth * pageHeight * 3</c> bytes) to
    /// the host, for the NetVips fallback when the GPU encode failed after a complete page.
    /// </summary>
    byte[] DownloadRgb(int pageWidth, int pageHeight);
}

/// <summary>
/// Maps a native <see cref="AvifGpuStatus"/> onto the CLR exception the engine's recovery classes on.
/// Out-of-memory joins the halve-and-retry descent; a CUDA fault is sticky (the engine disables the GPU
/// path process-wide); non-finite output is a model fault; an unsupported capability or a setup gap is
/// <see cref="AvifGpuUnavailableException"/>, which the engine answers with the CPU tiler. The two
/// avifgpu exception types are deliberately absent from <c>OnnxUpscaleEngine.IsModelFault</c>'s list: an
/// encoder failure says nothing about the model that produced the page.
/// </summary>
internal static class AvifGpuStatusMapping
{
    /// <summary>
    /// The exception <paramref name="status"/> maps to. <see cref="AvifGpuStatus.Ok"/> has no exception;
    /// passing it is a programming error and throws <see cref="ArgumentException"/>.
    /// </summary>
    internal static Exception ToException(AvifGpuStatus status, string message) =>
        status switch
        {
            AvifGpuStatus.Invalid => new AvifGpuNativeException(AvifGpuStatus.Invalid, message),
            AvifGpuStatus.Unsupported => new AvifGpuUnavailableException(message),
            AvifGpuStatus.OutOfMemory => new OutOfMemoryException(message),
            AvifGpuStatus.Cuda => new AvifGpuNativeException(AvifGpuStatus.Cuda, message),
            AvifGpuStatus.Encode => new AvifGpuNativeException(AvifGpuStatus.Encode, message),
            AvifGpuStatus.NonFinite => new NonFiniteModelOutputException(message),
            AvifGpuStatus.Ok => throw new ArgumentException(
                $"{nameof(AvifGpuStatus.Ok)} is not a failure.",
                nameof(status)
            ),
            _ => new AvifGpuNativeException(status, message),
        };

    /// <summary>Throws the mapped exception unless <paramref name="status"/> is <see cref="AvifGpuStatus.Ok"/>.</summary>
    internal static void ThrowIfFailed(int status, string message)
    {
        if (status != (int)AvifGpuStatus.Ok)
        {
            throw ToException((AvifGpuStatus)status, message);
        }
    }
}

/// <summary>
/// The production <see cref="IAvifGpuAccumulator"/>: a thin, allocation-conscious P/Invoke wrapper over
/// one native accumulator. Every call checks the returned status and translates it through
/// <see cref="AvifGpuStatusMapping"/>; the native error buffer is read before it is freed. The handle is
/// released deterministically — the tiler disposes the accumulator on every path out of a page, and
/// <see cref="Dispose"/> is idempotent.
/// </summary>
internal sealed class AvifGpuAccumulator : IAvifGpuAccumulator
{
    private IntPtr _acc;

    internal AvifGpuAccumulator(AvifGpuAccDescriptor descriptor)
    {
        IntPtr err = Marshal.AllocHGlobal(AvifGpuPInvoke.ErrLen);
        try
        {
            var nativeDesc = new AvifGpuAccDescriptorNative(
                descriptor.PageWidth,
                descriptor.PageHeight,
                descriptor.Scale,
                descriptor.TensorWidth,
                descriptor.TensorHeight,
                (int)descriptor.OutputDtype,
                descriptor.DeviceId
            );
            int status = AvifGpuPInvoke.avifgpu_acc_create(
                in nativeDesc,
                out IntPtr acc,
                err,
                AvifGpuPInvoke.ErrLen
            );
            if (status != (int)AvifGpuStatus.Ok)
            {
                throw AvifGpuStatusMapping.ToException(
                    (AvifGpuStatus)status,
                    NativeAvifGpuBackend.ReadError(err)
                );
            }

            _acc = acc;
        }
        finally
        {
            Marshal.FreeHGlobal(err);
        }
    }

    public IntPtr OutputBuffer
    {
        get
        {
            IntPtr buffer = AvifGpuPInvoke.avifgpu_acc_output_buffer(RequireHandle());
            if (buffer == IntPtr.Zero)
            {
                throw new AvifGpuNativeException(
                    AvifGpuStatus.Invalid,
                    "avifgpu_acc_output_buffer returned a null device pointer."
                );
            }

            return buffer;
        }
    }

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
        IntPtr handle = RequireHandle();
        IntPtr err = Marshal.AllocHGlobal(AvifGpuPInvoke.ErrLen);
        try
        {
            int status = AvifGpuPInvoke.avifgpu_acc_add_tile(
                handle,
                tileOutW,
                tileOutH,
                tensorOutW,
                tensorOutH,
                padLeft,
                padRight,
                padTop,
                padBottom,
                isLastInRow ? 1 : 0,
                err,
                AvifGpuPInvoke.ErrLen
            );
            if (status != (int)AvifGpuStatus.Ok)
            {
                throw AvifGpuStatusMapping.ToException(
                    (AvifGpuStatus)status,
                    NativeAvifGpuBackend.ReadError(err)
                );
            }
        }
        finally
        {
            Marshal.FreeHGlobal(err);
        }
    }

    public byte[] FinishEncode(
        int quality,
        bool mono,
        bool yuv444,
        bool palette,
        out AvifGpuStats stats
    )
    {
        IntPtr handle = RequireHandle();
        IntPtr err = Marshal.AllocHGlobal(AvifGpuPInvoke.ErrLen);
        try
        {
            var nativeStats = default(AvifGpuStatsNative);
            int status = AvifGpuPInvoke.avifgpu_acc_finish_encode(
                handle,
                quality,
                mono ? 1 : 0,
                yuv444 ? 1 : 0,
                palette ? 1 : 0,
                out IntPtr outAvif,
                out nuint outSize,
                ref nativeStats,
                err,
                AvifGpuPInvoke.ErrLen
            );
            if (status != (int)AvifGpuStatus.Ok)
            {
                throw AvifGpuStatusMapping.ToException(
                    (AvifGpuStatus)status,
                    NativeAvifGpuBackend.ReadError(err)
                );
            }

            // The native buffer is malloc()'d by the encode: every exit from here — including the
            // ones the copy itself throws (an out-of-range size, an allocation failure, a faulted
            // copy) — must hand it back, or the page's AVIF leaks for the life of the process.
            try
            {
                int length = checked((int)outSize);
                byte[] avif = new byte[length];
                if (length > 0)
                {
                    Marshal.Copy(outAvif, avif, 0, length);
                }

                stats = new AvifGpuStats(
                    nativeStats.GpuMs,
                    nativeStats.EntropyMs,
                    nativeStats.DeviceBytes,
                    nativeStats.Blocks
                );
                return avif;
            }
            finally
            {
                if (outAvif != IntPtr.Zero)
                {
                    AvifGpuPInvoke.avifgpu_free(outAvif);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(err);
        }
    }

    public byte[] DownloadRgb(int pageWidth, int pageHeight)
    {
        IntPtr handle = RequireHandle();
        long bytesLong = (long)pageWidth * pageHeight * 3;
        if (bytesLong > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"A {pageWidth}x{pageHeight} page downloads {bytesLong} RGB bytes, which exceeds the maximum array length."
            );
        }

        int bytes = (int)bytesLong;
        byte[] host = new byte[bytes];
        GCHandle pinned = GCHandle.Alloc(host, GCHandleType.Pinned);
        IntPtr err = Marshal.AllocHGlobal(AvifGpuPInvoke.ErrLen);
        try
        {
            int status = AvifGpuPInvoke.avifgpu_acc_download_rgb(
                handle,
                pinned.AddrOfPinnedObject(),
                (nuint)bytes,
                err,
                AvifGpuPInvoke.ErrLen
            );
            if (status != (int)AvifGpuStatus.Ok)
            {
                throw AvifGpuStatusMapping.ToException(
                    (AvifGpuStatus)status,
                    NativeAvifGpuBackend.ReadError(err)
                );
            }
        }
        finally
        {
            pinned.Free();
            Marshal.FreeHGlobal(err);
        }

        return host;
    }

    public void Dispose()
    {
        IntPtr handle = Interlocked.Exchange(ref _acc, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            AvifGpuPInvoke.avifgpu_acc_destroy(handle);
        }
    }

    private IntPtr RequireHandle() =>
        _acc == IntPtr.Zero ? throw new ObjectDisposedException(nameof(AvifGpuAccumulator)) : _acc;
}
