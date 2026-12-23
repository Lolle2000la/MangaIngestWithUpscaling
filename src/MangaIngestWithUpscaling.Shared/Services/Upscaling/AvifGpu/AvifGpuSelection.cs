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
    /// Device memory the GPU AVIF accumulator holds for the whole page (the page's RGB buffer plus the
    /// per-tile scratch), reserved out of the page's inference budget so the tile planner does not size
    /// tiles against memory the encoder already owns.
    /// </summary>
    internal const long GpuReservationBytes = 1280L * 1024 * 1024;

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
