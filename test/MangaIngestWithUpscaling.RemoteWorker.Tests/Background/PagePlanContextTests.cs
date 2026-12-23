using MangaIngestWithUpscaling.RemoteWorker.Background;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using SharedCompressionFormat = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.CompressionFormat;

namespace MangaIngestWithUpscaling.RemoteWorker.Tests.Background;

/// <summary>
/// The worker planner context must mirror the local engine's: resolved backend, effective fp16 and
/// the canonical extension token (".webp" rather than the enum name "Webp").
/// </summary>
public class PagePlanContextTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlanContext_UsesResolvedBackendAndResolveUseFp16()
    {
        var factory = Substitute.For<IOnnxSessionFactory>();
        factory.GetEffectiveBackend().Returns(GpuBackend.CUDA);
        var cfg = new UpscalerConfig { PreferredGpuBackend = GpuBackend.Auto, UseFp16 = null };

        PagePlanContext context = PageStreamClient.CreatePlanContext(
            Profile(SharedCompressionFormat.Webp, ScaleFactor.TwoX),
            cfg,
            factory,
            NullLogger.Instance
        );

        Assert.Equal(2, context.Scale);
        Assert.Equal(".webp", context.Format);
        Assert.Equal("CUDA", context.Backend);
        Assert.True(context.IsFp16);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void CreatePlanContext_HonoursAnExplicitUseFp16(bool configured, bool expected)
    {
        var factory = Substitute.For<IOnnxSessionFactory>();
        factory.GetEffectiveBackend().Returns(GpuBackend.CUDA);
        var cfg = new UpscalerConfig
        {
            PreferredGpuBackend = GpuBackend.Auto,
            UseFp16 = configured,
        };

        PagePlanContext context = PageStreamClient.CreatePlanContext(
            Profile(SharedCompressionFormat.Webp, ScaleFactor.TwoX),
            cfg,
            factory,
            NullLogger.Instance
        );

        Assert.Equal(expected, context.IsFp16);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlanContext_FallsBackToPreferredBackendWithoutAFactory()
    {
        var cfg = new UpscalerConfig { PreferredGpuBackend = GpuBackend.CPU, UseFp16 = null };

        PagePlanContext context = PageStreamClient.CreatePlanContext(
            Profile(SharedCompressionFormat.Webp, ScaleFactor.OneX),
            cfg,
            sessionFactory: null,
            NullLogger.Instance
        );

        Assert.Equal(1, context.Scale);
        Assert.Equal("CPU", context.Backend);
        Assert.False(context.IsFp16);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlanContext_WithoutAFactory_DoesNotProbeHardwareForFp16()
    {
        // With no session factory the backend preference is Auto and UseFp16 is unset; resolving
        // fp16 through ResolveUseFp16 would probe host Vulkan/GPU capability, so the no-factory
        // fallback must stay the deterministic old default.
        var cfg = new UpscalerConfig { PreferredGpuBackend = GpuBackend.Auto, UseFp16 = null };

        PagePlanContext context = PageStreamClient.CreatePlanContext(
            Profile(SharedCompressionFormat.Webp, ScaleFactor.TwoX),
            cfg,
            sessionFactory: null,
            NullLogger.Instance
        );

        Assert.Equal("Auto", context.Backend);
        Assert.False(context.IsFp16);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(SharedCompressionFormat.Webp, ".webp")]
    [InlineData(SharedCompressionFormat.Png, ".png")]
    [InlineData(SharedCompressionFormat.Jpg, ".jpg")]
    [InlineData(SharedCompressionFormat.Avif, ".avif")]
    public void CreatePlanContext_UsesTheCanonicalExtensionToken(
        SharedCompressionFormat format,
        string expected
    )
    {
        // The local engine's PagePlanContext uses MangaJaNaiWorkerClient.ToExtension; the enum name
        // ("Webp") made the worker's plan key differ from the local one.
        Assert.Equal(expected, MangaJaNaiWorkerClient.ToExtension(format));

        PagePlanContext context = PageStreamClient.CreatePlanContext(
            Profile(format, ScaleFactor.TwoX),
            new UpscalerConfig { PreferredGpuBackend = GpuBackend.Auto, UseFp16 = false },
            sessionFactory: null,
            NullLogger.Instance
        );

        Assert.Equal(expected, context.Format);
    }

    private static UpscalerProfile Profile(SharedCompressionFormat format, ScaleFactor scale) =>
        new()
        {
            Name = "test",
            CompressionFormat = format,
            ScalingFactor = scale,
            Quality = 80,
        };
}
