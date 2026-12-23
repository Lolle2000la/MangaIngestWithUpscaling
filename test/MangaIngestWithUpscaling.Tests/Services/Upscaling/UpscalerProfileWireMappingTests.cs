extern alias remote;

using Google.Protobuf;
using MangaIngestWithUpscaling.Api.Upscaling;
using Xunit;
using RemoteCompressionFormat = remote::MangaIngestWithUpscaling.Api.Upscaling.CompressionFormat;
using RemoteScaleFactor = remote::MangaIngestWithUpscaling.Api.Upscaling.ScaleFactor;
using RemoteTaskProcessor = remote::MangaIngestWithUpscaling.RemoteWorker.Background.RemoteTaskProcessor;
using RemoteUpscalerMethod = remote::MangaIngestWithUpscaling.Api.Upscaling.UpscalerMethod;
using RemoteUpscalerProfile = remote::MangaIngestWithUpscaling.Api.Upscaling.UpscalerProfile;
using SharedCompressionFormat = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.CompressionFormat;
using SharedScaleFactor = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.ScaleFactor;
using SharedUpscalerMethod = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerMethod;
using SharedUpscalerProfile = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerProfile;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Guards wire compatibility of the profile mapping. The server and worker map independently
/// because their generated protobuf types live in separate assemblies; this test sends real wire
/// bytes from the server mapper to the worker mapper so the two cannot drift silently.
/// </summary>
public class UpscalerProfileWireMappingTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(SharedCompressionFormat.Avif, SharedScaleFactor.OneX)]
    [InlineData(SharedCompressionFormat.Avif, SharedScaleFactor.TwoX)]
    [InlineData(SharedCompressionFormat.Avif, SharedScaleFactor.ThreeX)]
    [InlineData(SharedCompressionFormat.Avif, SharedScaleFactor.FourX)]
    [InlineData(SharedCompressionFormat.Png, SharedScaleFactor.OneX)]
    [InlineData(SharedCompressionFormat.Png, SharedScaleFactor.TwoX)]
    [InlineData(SharedCompressionFormat.Png, SharedScaleFactor.ThreeX)]
    [InlineData(SharedCompressionFormat.Png, SharedScaleFactor.FourX)]
    [InlineData(SharedCompressionFormat.Webp, SharedScaleFactor.OneX)]
    [InlineData(SharedCompressionFormat.Webp, SharedScaleFactor.TwoX)]
    [InlineData(SharedCompressionFormat.Webp, SharedScaleFactor.ThreeX)]
    [InlineData(SharedCompressionFormat.Webp, SharedScaleFactor.FourX)]
    [InlineData(SharedCompressionFormat.Jpg, SharedScaleFactor.OneX)]
    [InlineData(SharedCompressionFormat.Jpg, SharedScaleFactor.TwoX)]
    [InlineData(SharedCompressionFormat.Jpg, SharedScaleFactor.ThreeX)]
    [InlineData(SharedCompressionFormat.Jpg, SharedScaleFactor.FourX)]
    public void Profile_RoundTripsThroughRealWireBytes(
        SharedCompressionFormat format,
        SharedScaleFactor scale
    )
    {
        var domain = new SharedUpscalerProfile
        {
            Name = "Chapter 1",
            CompressionFormat = format,
            ScalingFactor = scale,
            UpscalerMethod = SharedUpscalerMethod.MangaJaNai,
            Quality = 83,
        };

        UpscalerProfile serverProto = UpscalingDistributionService.ToProtoProfile(domain);
        byte[] wire = serverProto.ToByteArray();
        RemoteUpscalerProfile workerProto = RemoteUpscalerProfile.Parser.ParseFrom(wire);
        SharedUpscalerProfile roundTripped = RemoteTaskProcessor.GetProfileFromResponse(
            workerProto
        );

        Assert.Equal("Chapter 1", roundTripped.Name);
        Assert.Equal(format, roundTripped.CompressionFormat);
        Assert.Equal(scale, roundTripped.ScalingFactor);
        Assert.Equal(SharedUpscalerMethod.MangaJaNai, roundTripped.UpscalerMethod);
        Assert.Equal(83, roundTripped.Quality);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NullProfile_UsesTheWorkerFallbackDefault()
    {
        SharedUpscalerProfile fallback = RemoteTaskProcessor.GetProfileFromResponse(null);

        Assert.Equal("None", fallback.Name);
        Assert.Equal(SharedCompressionFormat.Webp, fallback.CompressionFormat);
        Assert.Equal(75, fallback.Quality);
        Assert.Equal(SharedScaleFactor.OneX, fallback.ScalingFactor);
        Assert.Equal(SharedUpscalerMethod.MangaJaNai, fallback.UpscalerMethod);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void UnknownDomainEnums_MapToUnspecifiedAndTheWorkerFailsLoudly()
    {
        SharedUpscalerProfile unknownFormat = Profile();
        unknownFormat.CompressionFormat = (SharedCompressionFormat)99;
        UpscalerProfile formatProto = UpscalingDistributionService.ToProtoProfile(unknownFormat);
        Assert.Equal(CompressionFormat.Unspecified, formatProto.CompressionFormat);
        RemoteUpscalerProfile unknownFormatWire = RoundTrip(formatProto);
        Assert.Equal(RemoteCompressionFormat.Unspecified, unknownFormatWire.CompressionFormat);
        Assert.Throws<InvalidOperationException>(() =>
            RemoteTaskProcessor.GetProfileFromResponse(unknownFormatWire)
        );

        SharedUpscalerProfile unknownScale = Profile();
        unknownScale.ScalingFactor = (SharedScaleFactor)99;
        UpscalerProfile scaleProto = UpscalingDistributionService.ToProtoProfile(unknownScale);
        Assert.Equal(ScaleFactor.Unspecified, scaleProto.ScalingFactor);
        RemoteUpscalerProfile unknownScaleWire = RoundTrip(scaleProto);
        Assert.Equal(RemoteScaleFactor.Unspecified, unknownScaleWire.ScalingFactor);
        Assert.Throws<InvalidOperationException>(() =>
            RemoteTaskProcessor.GetProfileFromResponse(unknownScaleWire)
        );

        SharedUpscalerProfile unknownMethod = Profile();
        unknownMethod.UpscalerMethod = (SharedUpscalerMethod)99;
        UpscalerProfile methodProto = UpscalingDistributionService.ToProtoProfile(unknownMethod);
        Assert.Equal(UpscalerMethod.Unspecified, methodProto.UpscalerMethod);
        RemoteUpscalerProfile unknownMethodWire = RoundTrip(methodProto);
        Assert.Equal(RemoteUpscalerMethod.Unspecified, unknownMethodWire.UpscalerMethod);
        Assert.Throws<InvalidOperationException>(() =>
            RemoteTaskProcessor.GetProfileFromResponse(unknownMethodWire)
        );
    }

    private static SharedUpscalerProfile Profile() =>
        new()
        {
            Name = "test",
            CompressionFormat = SharedCompressionFormat.Webp,
            ScalingFactor = SharedScaleFactor.TwoX,
            UpscalerMethod = SharedUpscalerMethod.MangaJaNai,
            Quality = 80,
        };

    private static RemoteUpscalerProfile RoundTrip(UpscalerProfile proto) =>
        RemoteUpscalerProfile.Parser.ParseFrom(proto.ToByteArray());
}
