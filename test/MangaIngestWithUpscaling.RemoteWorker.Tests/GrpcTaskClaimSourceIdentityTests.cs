using Grpc.Core;
using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.RemoteWorker.Background;
using NSubstitute;

namespace MangaIngestWithUpscaling.RemoteWorker.Tests;

[Collection("GrpcHintRpcLatch")]
public class GrpcTaskClaimSourceIdentityTests : IDisposable
{
    public GrpcTaskClaimSourceIdentityTests() => GrpcTaskClaimSource.ResetHintRpcLatchForTests();

    public void Dispose()
    {
        GrpcTaskClaimSource.ResetHintRpcLatchForTests();
        GC.SuppressFinalize(this);
    }

    private static AsyncUnaryCall<UpscaleTaskDelegationResponse> CreateResponseCall(
        UpscaleTaskDelegationResponse response
    ) =>
        new(
            Task.FromResult(response),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => { }
        );

    [Fact]
    public async Task RequestTaskWithHintAsync_SendsEngineIdentity_WhenProviderSupplied()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RequestTaskRequest? captured = null;

        var client = Substitute.For<UpscalingService.UpscalingServiceClient>();
        client
            .RequestUpscaleTaskWithHintAsync(
                Arg.Do<RequestTaskRequest>(r => captured = r),
                Arg.Any<Metadata?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => CreateResponseCall(new UpscaleTaskDelegationResponse { TaskId = -1 }));

        var provider = Substitute.For<IEngineIdentityProvider>();
        provider.Upscaler.Returns("onnx-cuda-v1");

        var source = new GrpcTaskClaimSource(client, provider);
        UpscaleTaskDelegationResponse response = await source.RequestTaskWithHintAsync(ct);

        Assert.Equal(-1, response.TaskId);
        Assert.NotNull(captured);
        Assert.Equal("onnx-cuda-v1", captured.EngineIdentity);
    }

    [Fact]
    public async Task RequestTaskWithHintAsync_LeavesEngineIdentityEmpty_WithLegacyConstructor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RequestTaskRequest? captured = null;

        var client = Substitute.For<UpscalingService.UpscalingServiceClient>();
        client
            .RequestUpscaleTaskWithHintAsync(
                Arg.Do<RequestTaskRequest>(r => captured = r),
                Arg.Any<Metadata?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => CreateResponseCall(new UpscaleTaskDelegationResponse { TaskId = -1 }));

        var source = new GrpcTaskClaimSource(client);
        UpscaleTaskDelegationResponse response = await source.RequestTaskWithHintAsync(ct);

        Assert.Equal(-1, response.TaskId);
        Assert.NotNull(captured);
        Assert.Equal(string.Empty, captured.EngineIdentity);
    }
}
