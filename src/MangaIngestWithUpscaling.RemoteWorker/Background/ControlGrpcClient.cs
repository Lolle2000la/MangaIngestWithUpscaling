using MangaIngestWithUpscaling.Api.Upscaling;

namespace MangaIngestWithUpscaling.RemoteWorker.Background;

/// <summary>
/// Wraps a gRPC client bound to a dedicated TCP/HTTP/2 connection for control RPCs
/// (<c>KeepAlive</c>, <c>RequestUpscaleTaskWithHint</c>, <c>CheckConnection</c>,
/// <c>ReleaseTask</c>, <c>ReportTaskFailed</c>, and progress pings) so bulk <c>GetPages</c> and
/// <c>UploadPage</c> transfers cannot head-of-line block them on the same connection.
/// </summary>
public sealed class ControlGrpcClient(UpscalingService.UpscalingServiceClient client)
{
    public UpscalingService.UpscalingServiceClient Client { get; } = client;
}
