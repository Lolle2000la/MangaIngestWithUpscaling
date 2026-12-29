using Grpc.Core;
using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.RemoteWorker.Background;
using MangaIngestWithUpscaling.RemoteWorker.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace MangaIngestWithUpscaling.RemoteWorker.Tests.Background;

public class GrpcTaskClaimSourceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequestTaskWithHintAsync_SendsWorkerHintsAndCapabilities()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RequestTaskRequest? captured = null;
        var client = Substitute.For<UpscalingService.UpscalingServiceClient>();
        client
            .RequestUpscaleTaskWithHintAsync(
                Arg.Do<RequestTaskRequest>(r => captured = r),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => Unary(new UpscaleTaskDelegationResponse { TaskId = 7 }));

        var source = new GrpcTaskClaimSource(client);

        UpscaleTaskDelegationResponse response = await source.RequestTaskWithHintAsync(ct);

        Assert.Equal(7, response.TaskId);
        Assert.NotNull(captured);
        Assert.True(captured.Prefetch);
        Assert.False(string.IsNullOrWhiteSpace(captured.WorkerId));
        Assert.Equal($"remote:{Environment.MachineName}", captured.GroupId);
        Assert.Equal(1, captured.SlotCount);
        Assert.Equal(1, captured.PrefetchCapacity);
        Assert.Contains("ml.upscale", captured.Capabilities);
        Assert.Contains("ml.split-detect", captured.Capabilities);
        Assert.Contains(
            $"detector:v{SplitDetectionService.CURRENT_DETECTOR_VERSION}",
            captured.Capabilities
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequestTaskWithHintAsync_PrefetchDisabled_SendsSingleSlotAndUsesControlClient()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RequestTaskRequest? captured = null;
        var dataClient = Substitute.For<UpscalingService.UpscalingServiceClient>();
        var controlServiceClient = Substitute.For<UpscalingService.UpscalingServiceClient>();
        controlServiceClient
            .RequestUpscaleTaskWithHintAsync(
                Arg.Do<RequestTaskRequest>(r => captured = r),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => Unary(new UpscaleTaskDelegationResponse { TaskId = 11 }));

        var source = new GrpcTaskClaimSource(
            dataClient,
            null,
            Options.Create(new WorkerConfig { EnableCrossChapterPrefetch = false }),
            null,
            new ControlGrpcClient(controlServiceClient)
        );

        UpscaleTaskDelegationResponse response = await source.RequestTaskWithHintAsync(ct);

        Assert.Equal(11, response.TaskId);
        Assert.NotNull(captured);
        Assert.Equal(1, captured.SlotCount);
        Assert.Equal(0, captured.PrefetchCapacity);
        _ = dataClient
            .DidNotReceive()
            .RequestUpscaleTaskWithHintAsync(
                Arg.Any<RequestTaskRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequestTaskWithHintAsync_Unimplemented_PropagatesRpcException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var client = Substitute.For<UpscalingService.UpscalingServiceClient>();
        client
            .RequestUpscaleTaskWithHintAsync(
                Arg.Any<RequestTaskRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Throws(new RpcException(new Status(StatusCode.Unimplemented, "no such RPC")));

        var firstSource = new GrpcTaskClaimSource(client);
        var firstEx = await Assert.ThrowsAsync<RpcException>(() =>
            firstSource.RequestTaskWithHintAsync(ct)
        );
        Assert.Equal(StatusCode.Unimplemented, firstEx.StatusCode);

        var secondSource = new GrpcTaskClaimSource(client);
        var secondEx = await Assert.ThrowsAsync<RpcException>(() =>
            secondSource.RequestTaskWithHintAsync(ct)
        );
        Assert.Equal(StatusCode.Unimplemented, secondEx.StatusCode);

        _ = client
            .Received(2)
            .RequestUpscaleTaskWithHintAsync(
                Arg.Any<RequestTaskRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisconnectAsync_SendsWorkerIdAndReason_UsingControlClientAndBoundedDeadline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DisconnectWorkerRequest? captured = null;
        DateTime? capturedDeadline = null;
        var dataClient = Substitute.For<UpscalingService.UpscalingServiceClient>();
        var controlServiceClient = Substitute.For<UpscalingService.UpscalingServiceClient>();
        controlServiceClient
            .DisconnectWorkerAsync(
                Arg.Do<DisconnectWorkerRequest>(r => captured = r),
                Arg.Any<Metadata>(),
                Arg.Do<DateTime?>(d => capturedDeadline = d),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
                Unary(new DisconnectWorkerResponse { Acknowledged = true, ReleasedTasks = 1 })
            );

        var source = new GrpcTaskClaimSource(
            dataClient,
            null,
            Options.Create(new WorkerConfig { WorkerId = "worker-42" }),
            null,
            new ControlGrpcClient(controlServiceClient)
        );

        DateTime before = DateTime.UtcNow;
        bool acknowledged = await source.DisconnectAsync("shutdown", ct);

        Assert.True(acknowledged);
        Assert.NotNull(captured);
        Assert.Equal("worker-42", captured.WorkerId);
        Assert.Equal("shutdown", captured.Reason);
        Assert.NotNull(capturedDeadline);
        Assert.InRange(capturedDeadline.Value - before, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        _ = dataClient
            .DidNotReceive()
            .DisconnectWorkerAsync(
                Arg.Any<DisconnectWorkerRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(StatusCode.Unimplemented)]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Cancelled)]
    public async Task DisconnectAsync_HarmlessRpcStatus_ReturnsFalseWithoutThrowing(StatusCode code)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var client = Substitute.For<UpscalingService.UpscalingServiceClient>();
        client
            .DisconnectWorkerAsync(
                Arg.Any<DisconnectWorkerRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Throws(new RpcException(new Status(code, "ignored")));

        var source = new GrpcTaskClaimSource(client);

        bool acknowledged = await source.DisconnectAsync("shutdown", ct);

        Assert.False(acknowledged);
    }

    private static AsyncUnaryCall<T> Unary<T>(T value) =>
        new(
            Task.FromResult(value),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => { }
        );
}
