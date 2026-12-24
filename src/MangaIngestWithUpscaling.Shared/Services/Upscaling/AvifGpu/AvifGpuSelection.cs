using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.AvifGpu;

/// <summary>
/// The pure decision for whether a page's AVIF encode runs on the GPU encoder, with no I/O of its own:
/// the device probe arrives as a delegate so the caller controls when (and whether) it runs, and the
/// tests can assert it is never called when the answer is already no.
/// <para>
/// The rules, in order: only AVIF pages are candidates (every other format uses the libvips writer
/// whatever the setting says); an explicit <see cref="AvifEncoder.NetVips"/> never touches the GPU; a
/// path disabled by a sticky CUDA fault never runs again; the page must resolve to the CUDA backend
/// (the encoder is a CUDA library); the device probe must pass — and the probe is only reached once the
/// first four gates have said yes, so a CPU or WebGPU page never pays for a dlopen; and the page's
/// output must fit the encoder's limits.
/// </para>
/// </summary>
internal static class AvifGpuSelection
{
    /// <summary>
    /// The longest side the GPU encoder will write: the wrapper's 16-bit sequence-header side limit
    /// (<c>AVIFGPU_MAX_SIDE</c> in <c>native/av1gpu/wrapper/avifgpu.h</c>), not an AV1 level
    /// dimension; keep the pair in sync.
    /// </summary>
    internal const int MaxAvifSide = 65536;

    /// <summary>
    /// The most output pixels the GPU encoder will write: 67,108,864 px (8192x8192). This is a
    /// device-memory bound, not an AV1 level limit (AV1 level 6.x MaxPicSize is 35,651,584 px, the
    /// AVIF Advanced profile's single-image cap; level 6.3's maximum dimensions are 16384x8704):
    /// pages above that cap are encoded with <c>seq_level_idx 31</c> (maximum parameters, no level
    /// constraints), matching the CPU NetVips/libaom path; the encoded AVIF carries no AVIF
    /// profile claim. Keep equal to <c>AVIFGPU_MAX_PAGE_PIXELS</c> in
    /// <c>native/av1gpu/wrapper/avifgpu.h</c> (pinned by a test).
    /// </summary>
    internal const long MaxAvifOutputPixels = 67_108_864;

    /// <summary>
    /// The floor of the device memory the GPU AVIF encoder reserves out of a page's inference
    /// budget: never less than 1280 MiB, however small the page, so the tile planner does not size
    /// tiles against memory the encoder already owns. Larger pages reserve an estimate from
    /// <see cref="EstimateGpuAvifEncodeBytes"/> instead.
    /// </summary>
    internal const long GpuReservationBytes = 1280L * 1024 * 1024;

    /// <summary>
    /// Fixed device memory the tiled GPU AVIF encode path needs beyond the per-pixel term
    /// (accumulator buffers, encoder tables and the tile scratch), rounded up from the measured
    /// ~0.49 GiB fixed part.
    /// </summary>
    internal const long TiledEncodeFixedBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Per-output-pixel device memory of the tiled GPU AVIF encode path, rounded up from the
    /// measured ~32 B/px.
    /// </summary>
    internal const long TiledEncodeBytesPerPixel = 32;

    /// <summary>
    /// Fixed device memory the whole-page (1×1) GPU AVIF encode path needs beyond the per-pixel
    /// term, rounded up from the measured ~0.25 GiB fixed part.
    /// </summary>
    internal const long WholePageEncodeFixedBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Per-output-pixel device memory of the whole-page (1×1) GPU AVIF encode path, rounded up
    /// from the measured ~53 B/px.
    /// </summary>
    internal const long WholePageEncodeBytesPerPixel = 53;

    /// <summary>
    /// Extra margin added to every GPU AVIF encode estimate so it exceeds the measured anchors
    /// (isolated av1gpu peaks ~1.83 GiB at 46.7 MP and ~2.43 GiB at 67.1 MP tiled, ~2.5/3.5 GiB
    /// whole-page).
    /// </summary>
    internal const long EncodeEstimateSafetyMarginBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Extra free VRAM required after the encoder estimate before proactive eviction stops (or
    /// is skipped): live free VRAM must reach the estimate plus this headroom before the page's
    /// session is acquired.
    /// </summary>
    internal const long EvictionHeadroomBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Estimates the device memory a GPU AVIF encode will need for a page of
    /// <paramref name="outputPixels"/> pixels, saturating rather than wrapping: tiled splits need
    /// ~0.49 GiB + 32 B/px and whole-page 1×1 splits ~0.25 GiB + 53 B/px (measured anchors:
    /// ~1.83 GiB at 46,727,168 px and ~2.43 GiB at 67,108,864 px tiled; ~2.5/3.5 GiB whole-page).
    /// The constants round up and add <see cref="EncodeEstimateSafetyMarginBytes"/>, so the
    /// estimate exceeds the measured anchors, and <see cref="GpuReservationBytes"/> remains the
    /// floor for small pages.
    /// </summary>
    internal static long EstimateGpuAvifEncodeBytes(long outputPixels, bool wholePage)
    {
        long pixels = Math.Max(0, outputPixels);
        long fixedBytes = wholePage ? WholePageEncodeFixedBytes : TiledEncodeFixedBytes;
        long bytesPerPixel = wholePage ? WholePageEncodeBytesPerPixel : TiledEncodeBytesPerPixel;

        // Saturate instead of wrapping past long.MaxValue.
        if (pixels > (long.MaxValue - fixedBytes - EncodeEstimateSafetyMarginBytes) / bytesPerPixel)
        {
            return long.MaxValue;
        }

        long estimate = fixedBytes + (pixels * bytesPerPixel) + EncodeEstimateSafetyMarginBytes;
        return Math.Max(GpuReservationBytes, estimate);
    }

    /// <summary>
    /// Output pixel count of a page at <paramref name="scale"/>: width × height × scale²,
    /// saturating at <see cref="long.MaxValue"/> on overflow so huge inputs cannot wrap negative.
    /// Callers use this instead of multiplying the ints in place. A zero or negative dimension or
    /// scale yields 0.
    /// </summary>
    internal static long OutputPixelCount(int width, int height, int scale)
    {
        if (width <= 0 || height <= 0 || scale <= 0)
        {
            return 0;
        }

        long widthLong = width;
        long heightLong = height;
        if (widthLong > long.MaxValue / heightLong)
        {
            return long.MaxValue;
        }

        long pixels = widthLong * heightLong;

        // An int squared fits a long, so the scale square cannot overflow on its own.
        long scaleLong = scale;
        long scaleSquared = scaleLong * scaleLong;
        if (pixels > long.MaxValue / scaleSquared)
        {
            return long.MaxValue;
        }

        return pixels * scaleSquared;
    }

    /// <summary>
    /// Whether this page's AVIF encode should run on the GPU. <paramref name="probeDevice"/> is called
    /// only when the page is an AVIF page, the encoder is not pinned to NetVips, the path is not
    /// disabled and the backend is CUDA — the answer is already determined without it otherwise, and a
    /// probe (a dlopen of the native library) must not be paid for on pages that can never use it.
    /// </summary>
    /// <param name="fallbackReason">
    /// Why the page does not qualify, for the one-shot warning an explicit <see cref="AvifEncoder.Av1Gpu"/>
    /// gets; null when the page qualifies.
    /// </param>
    internal static bool IsEligible(
        CompressionFormat format,
        GpuBackend backend,
        AvifEncoder encoder,
        bool gpuDisabled,
        int deviceId,
        int width,
        int height,
        int scale,
        Func<int, bool> probeDevice,
        out string? fallbackReason
    )
    {
        fallbackReason = null;

        if (format != CompressionFormat.Avif)
        {
            fallbackReason = $"{format} pages use the libvips writer, not the GPU encoder";
            return false;
        }

        if (encoder == AvifEncoder.NetVips)
        {
            fallbackReason = "the NetVips encoder is configured";
            return false;
        }

        if (gpuDisabled)
        {
            fallbackReason = "the GPU AVIF path is disabled after a CUDA fault";
            return false;
        }

        if (backend != GpuBackend.CUDA)
        {
            fallbackReason = $"the page resolves to the {backend} backend, not CUDA";
            return false;
        }

        if (!probeDevice(deviceId))
        {
            fallbackReason = "the avifgpu native encoder is unavailable on this device";
            return false;
        }

        long outputWidth = (long)width * scale;
        long outputHeight = (long)height * scale;
        if (outputWidth > MaxAvifSide || outputHeight > MaxAvifSide)
        {
            fallbackReason =
                $"the {outputWidth}x{outputHeight} output exceeds the GPU encoder's {MaxAvifSide} px side limit";
            return false;
        }

        if (outputWidth * outputHeight > MaxAvifOutputPixels)
        {
            fallbackReason =
                $"the {outputWidth}x{outputHeight} output exceeds the GPU encoder's {MaxAvifOutputPixels} pixel limit";
            return false;
        }

        return true;
    }
}
