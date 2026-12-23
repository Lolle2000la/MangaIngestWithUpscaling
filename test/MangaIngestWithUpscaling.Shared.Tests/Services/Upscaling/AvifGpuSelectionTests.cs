using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.AvifGpu;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
/// The GPU-AVIF eligibility decision and the native status → exception mapping. Both are pure: the
/// probe arrives as a delegate, so these tests assert exactly when the (cached, possibly dlopen-ing)
/// probe runs and which CLR exception each native status becomes.
/// </summary>
public class AvifGpuSelectionTests
{
    private const int DeviceId = 0;

    private static bool IsEligible(
        CompressionFormat format,
        GpuBackend backend,
        AvifEncoder encoder,
        bool gpuDisabled,
        int width,
        int height,
        int scale,
        bool probeOk,
        out int probeCalls,
        out string? fallbackReason
    )
    {
        int calls = 0;
        bool result = AvifGpuSelection.IsEligible(
            format,
            backend,
            encoder,
            gpuDisabled,
            DeviceId,
            width,
            height,
            scale,
            _ =>
            {
                calls++;
                return probeOk;
            },
            out fallbackReason
        );
        probeCalls = calls;
        return result;
    }

    [Fact]
    public void AvifOnCudaWithAHealthyProbeQualifies()
    {
        bool eligible = IsEligible(
            CompressionFormat.Avif,
            GpuBackend.CUDA,
            AvifEncoder.Auto,
            gpuDisabled: false,
            width: 1000,
            height: 1400,
            scale: 2,
            probeOk: true,
            out int probeCalls,
            out string? reason
        );

        Assert.True(eligible);
        Assert.Equal(1, probeCalls);
        Assert.Null(reason);
    }

    [Theory]
    [InlineData(CompressionFormat.Png)]
    [InlineData(CompressionFormat.Webp)]
    [InlineData(CompressionFormat.Jpg)]
    public void NonAvifPagesNeverQualifyAndNeverProbe(CompressionFormat format)
    {
        // A page that is not AVIF uses the libvips writer whatever the setting says, and paying for
        // the native probe (a dlopen on a host without the library) would be pure waste.
        bool eligible = IsEligible(
            format,
            GpuBackend.CUDA,
            AvifEncoder.Av1Gpu,
            gpuDisabled: false,
            width: 100,
            height: 100,
            scale: 2,
            probeOk: true,
            out int probeCalls,
            out string? reason
        );

        Assert.False(eligible);
        Assert.Equal(0, probeCalls);
        Assert.NotNull(reason);
    }

    [Fact]
    public void ExplicitNetVipsNeverQualifiesAndNeverProbes()
    {
        bool eligible = IsEligible(
            CompressionFormat.Avif,
            GpuBackend.CUDA,
            AvifEncoder.NetVips,
            gpuDisabled: false,
            width: 100,
            height: 100,
            scale: 2,
            probeOk: true,
            out int probeCalls,
            out string? reason
        );

        Assert.False(eligible);
        Assert.Equal(0, probeCalls);
        Assert.Contains("NetVips", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(GpuBackend.Auto)]
    [InlineData(GpuBackend.WebGPU)]
    [InlineData(GpuBackend.DirectML)]
    [InlineData(GpuBackend.CPU)]
    public void NonCudaBackendsNeverQualifyAndNeverProbe(GpuBackend backend)
    {
        // The encoder is a CUDA library; a page that resolves to another backend falls back to
        // NetVips without ever touching the native library.
        bool eligible = IsEligible(
            CompressionFormat.Avif,
            backend,
            AvifEncoder.Auto,
            gpuDisabled: false,
            width: 100,
            height: 100,
            scale: 2,
            probeOk: true,
            out int probeCalls,
            out string? reason
        );

        Assert.False(eligible);
        Assert.Equal(0, probeCalls);
        Assert.Contains(backend.ToString(), reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedProbeOnCudaDisqualifiesThePage()
    {
        bool eligible = IsEligible(
            CompressionFormat.Avif,
            GpuBackend.CUDA,
            AvifEncoder.Auto,
            gpuDisabled: false,
            width: 100,
            height: 100,
            scale: 2,
            probeOk: false,
            out int probeCalls,
            out string? reason
        );

        Assert.False(eligible);
        Assert.Equal(1, probeCalls);
        Assert.Contains("unavailable", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ADisabledPathNeverQualifiesAndNeverProbes()
    {
        // Sticky CUDA fault: the path is off for the rest of the process.
        bool eligible = IsEligible(
            CompressionFormat.Avif,
            GpuBackend.CUDA,
            AvifEncoder.Av1Gpu,
            gpuDisabled: true,
            width: 100,
            height: 100,
            scale: 2,
            probeOk: true,
            out int probeCalls,
            out string? reason
        );

        Assert.False(eligible);
        Assert.Equal(0, probeCalls);
        Assert.Contains("disabled", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void APageWiderThanTheSideLimitDisqualifies()
    {
        bool eligible = IsEligible(
            CompressionFormat.Avif,
            GpuBackend.CUDA,
            AvifEncoder.Auto,
            gpuDisabled: false,
            width: 40000,
            height: 10,
            scale: 2, // 80000 px wide > 65536
            probeOk: true,
            out _,
            out string? reason
        );

        Assert.False(eligible);
        Assert.Contains("side limit", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void APageWithMoreOutputPixelsThanTheLimitDisqualifies()
    {
        // 6000x6000 at 2x is 12000x12000 = 144,000,000 px > 35,651,584 (AV1 level 6.3).
        bool eligible = IsEligible(
            CompressionFormat.Avif,
            GpuBackend.CUDA,
            AvifEncoder.Auto,
            gpuDisabled: false,
            width: 6000,
            height: 6000,
            scale: 2,
            probeOk: true,
            out _,
            out string? reason
        );

        Assert.False(eligible);
        Assert.Contains("pixel limit", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void APageExactlyAtThePixelLimitQualifiesAndOnePixelOverDoesNot()
    {
        // 4096 x 8704 at 1x is exactly 35,651,584 output pixels — the AV1 level 6.3 limit — and
        // both sides are under the 65536 px side limit, so the page qualifies. One pixel wider
        // crosses the limit and must fall back.
        bool atLimit = IsEligible(
            CompressionFormat.Avif,
            GpuBackend.CUDA,
            AvifEncoder.Auto,
            gpuDisabled: false,
            width: 4096,
            height: 8704,
            scale: 1,
            probeOk: true,
            out _,
            out _
        );
        Assert.True(atLimit);

        bool oneOver = IsEligible(
            CompressionFormat.Avif,
            GpuBackend.CUDA,
            AvifEncoder.Auto,
            gpuDisabled: false,
            width: 4097,
            height: 8704,
            scale: 1,
            probeOk: true,
            out _,
            out string? reason
        );
        Assert.False(oneOver);
        Assert.Contains("pixel limit", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void APageExactlyAtTheSideLimitQualifies()
    {
        // 65536 x 1 at 1x: the side is exactly the limit, the pixel count is far under it.
        bool atLimit = IsEligible(
            CompressionFormat.Avif,
            GpuBackend.CUDA,
            AvifEncoder.Auto,
            gpuDisabled: false,
            width: 65536,
            height: 1,
            scale: 1,
            probeOk: true,
            out _,
            out _
        );
        Assert.True(atLimit);
    }

    [Theory]
    [InlineData(AvifGpuStatus.Invalid)]
    [InlineData(AvifGpuStatus.Cuda)]
    [InlineData(AvifGpuStatus.Encode)]
    public void NativeFaultStatusesMapToAvifGpuNativeException(AvifGpuStatus status)
    {
        Exception mapped = AvifGpuStatusMapping.ToException(status, "native said no");

        AvifGpuNativeException native = Assert.IsType<AvifGpuNativeException>(mapped);
        Assert.Equal(status, native.Status);
        Assert.Contains("native said no", native.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsupportedMapsToUnavailableAndMemoryMapsToOutOfMemory()
    {
        AvifGpuUnavailableException unavailable = Assert.IsType<AvifGpuUnavailableException>(
            AvifGpuStatusMapping.ToException(AvifGpuStatus.Unsupported, "no encoder here")
        );
        Assert.Contains("no encoder here", unavailable.Message, StringComparison.Ordinal);

        OutOfMemoryException oom = Assert.IsType<OutOfMemoryException>(
            AvifGpuStatusMapping.ToException(AvifGpuStatus.OutOfMemory, "device full")
        );
        Assert.Contains("device full", oom.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NonFiniteMapsToTheModelFaultTypeTheEngineAlreadyRecoversOn()
    {
        NonFiniteModelOutputException mapped = Assert.IsType<NonFiniteModelOutputException>(
            AvifGpuStatusMapping.ToException(AvifGpuStatus.NonFinite, "NaN in the page")
        );
        Assert.Contains("NaN in the page", mapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OkIsNotAFailure()
    {
        Assert.Throws<ArgumentException>(() =>
            AvifGpuStatusMapping.ToException(AvifGpuStatus.Ok, "not a failure")
        );
        AvifGpuStatusMapping.ThrowIfFailed((int)AvifGpuStatus.Ok, "nothing");
    }

    [Fact]
    public void ThrowIfFailedThrowsTheMappedExceptionForAFailedStatus()
    {
        AvifGpuNativeException ex = Assert.Throws<AvifGpuNativeException>(() =>
            AvifGpuStatusMapping.ThrowIfFailed((int)AvifGpuStatus.Cuda, "device lost")
        );
        Assert.Equal(AvifGpuStatus.Cuda, ex.Status);
    }

    [Fact]
    public void AvifGpuExceptionsAreNeverModelFaults()
    {
        // An encoder failure says nothing about the model that produced the page: the engine must
        // not invalidate the session, mark the model unusable or demote the provider over one.
        Assert.False(
            OnnxUpscaleEngine.IsModelFault(
                new AvifGpuNativeException(AvifGpuStatus.Encode, "encode failed")
            )
        );
        Assert.False(
            OnnxUpscaleEngine.IsModelFault(
                new AvifGpuNativeException(AvifGpuStatus.Cuda, "device lost")
            )
        );
        Assert.False(OnnxUpscaleEngine.IsModelFault(new AvifGpuUnavailableException("no library")));
    }

    [Fact]
    public void NonFiniteFromTheEncoderRemainsAModelFault()
    {
        // The one avifgpu status that IS the model's fault: non-finite accumulated pixels mean the
        // model produced NaN/Inf, and the engine's existing NonFinite recovery must see it.
        Assert.True(
            OnnxUpscaleEngine.IsModelFault(
                AvifGpuStatusMapping.ToException(AvifGpuStatus.NonFinite, "NaN")
            )
        );
    }
}
