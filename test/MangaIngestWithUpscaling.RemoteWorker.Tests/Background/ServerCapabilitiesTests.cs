using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.RemoteWorker.Background;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Xunit;

namespace MangaIngestWithUpscaling.RemoteWorker.Tests.Background;

[CollectionDefinition("ServerCapabilitiesState", DisableParallelization = true)]
public sealed class ServerCapabilitiesStateCollection { }

/// <summary>
/// Pins the worker-side capability handshake: a legacy server advertising 0 negotiates nothing and
/// keeps every optional feature on its legacy wire shape, while a new server's bits are intersected
/// with what this worker speaks. The static state is reset before and after every test.
/// </summary>
[Collection("ServerCapabilitiesState")]
public class ServerCapabilitiesTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Negotiate_LegacyServerAdvertisesZero_StoresNone()
    {
        ServerCapabilities.Reset();
        try
        {
            UpscalingCapabilities negotiated = ServerCapabilities.Negotiate(0);

            Assert.Equal(UpscalingCapabilities.None, negotiated);
            Assert.Equal(UpscalingCapabilities.None, ServerCapabilities.Negotiated);
            Assert.False(ServerCapabilities.Has(UpscalingCapabilities.DurableSpool));
            Assert.False(ServerCapabilities.Has(UpscalingCapabilities.AttemptBoundUploads));
        }
        finally
        {
            ServerCapabilities.Reset();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Negotiate_NewServerBits_StoresTheIntersectionWithWorkerSupport()
    {
        ServerCapabilities.Reset();
        try
        {
            int advertised =
                (int)UpscalingCapabilities.DurableSpool
                | (int)UpscalingCapabilities.AttemptBoundUploads;

            UpscalingCapabilities negotiated = ServerCapabilities.Negotiate(advertised);

            Assert.Equal(
                UpscalingCapabilities.DurableSpool | UpscalingCapabilities.AttemptBoundUploads,
                negotiated
            );
            Assert.Equal(negotiated, ServerCapabilities.Negotiated);
            Assert.True(ServerCapabilities.Has(UpscalingCapabilities.DurableSpool));
            Assert.True(ServerCapabilities.Has(UpscalingCapabilities.AttemptBoundUploads));
            Assert.False(ServerCapabilities.Has(UpscalingCapabilities.SessionMetrics));
        }
        finally
        {
            ServerCapabilities.Reset();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Negotiate_UnknownFutureServerBits_AreDropped()
    {
        ServerCapabilities.Reset();
        try
        {
            const int unknownFutureBit = 1 << 20;
            UpscalingCapabilities negotiated = ServerCapabilities.Negotiate(
                unknownFutureBit | (int)UpscalingCapabilities.DurableSpool
            );

            Assert.Equal(UpscalingCapabilities.DurableSpool, negotiated);
            Assert.Equal(UpscalingCapabilities.DurableSpool, ServerCapabilities.Negotiated);
        }
        finally
        {
            ServerCapabilities.Reset();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateHandshakeRequest_AdvertisesTheWorkerCapabilitiesAndProtocolRange()
    {
        CheckConnectionRequest request = ServerCapabilities.CreateHandshakeRequest();

        Assert.Equal(UpscalingProtocolVersion.Current, request.ProtocolVersion);
        Assert.Equal(UpscalingProtocolVersion.MinSupported, request.MinSupportedProtocolVersion);
        Assert.Equal((int)UpscalingCapabilities.Supported, request.Capabilities);
    }
}
