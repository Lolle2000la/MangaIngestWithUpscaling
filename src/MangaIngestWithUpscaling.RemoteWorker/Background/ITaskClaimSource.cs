using MangaIngestWithUpscaling.Api.Upscaling;

namespace MangaIngestWithUpscaling.RemoteWorker.Background;

/// <summary>
/// The claim half of the distribution RPC, isolated so the task loop can be driven by a fake without
/// a live gRPC channel. The production implementation owns the prefetch hint and the call deadline.
/// </summary>
public interface ITaskClaimSource
{
    /// <summary>
    /// Claims the next task using the prefetch hint. A response with <c>TaskId == -1</c> means there
    /// is no work.
    /// </summary>
    Task<UpscaleTaskDelegationResponse> RequestTaskWithHintAsync(CancellationToken stoppingToken);
}

/// <summary>
/// <see cref="ITaskClaimSource" /> over the generated gRPC client. Always calls
/// <c>RequestUpscaleTaskWithHint</c> with no unhinted fallback.
/// </summary>
public sealed class GrpcTaskClaimSource(
    UpscalingService.UpscalingServiceClient client,
    IEngineIdentityProvider? engineIdentityProvider
) : ITaskClaimSource
{
    public GrpcTaskClaimSource(UpscalingService.UpscalingServiceClient client)
        : this(client, null) { }

    public async Task<UpscaleTaskDelegationResponse> RequestTaskWithHintAsync(
        CancellationToken stoppingToken
    )
    {
        var req = new RequestTaskRequest
        {
            Prefetch = true,
            WorkerId = Environment.MachineName,
            GroupId = $"remote:{Environment.MachineName}",
            SlotCount = 1,
        };
        if (engineIdentityProvider is not null)
        {
            string identity = engineIdentityProvider.Upscaler;
            if (!string.IsNullOrWhiteSpace(identity))
            {
                req.EngineIdentity = identity;
            }
        }
        req.Capabilities.Add("ml.upscale");
        req.Capabilities.Add("ml.split-detect");
        req.Capabilities.Add(
            $"detector:v{MangaIngestWithUpscaling.Shared.Services.Analysis.SplitDetectionService.CURRENT_DETECTOR_VERSION}"
        );
        return await client.RequestUpscaleTaskWithHintAsync(
            req,
            deadline: DateTime.UtcNow.AddSeconds(15),
            cancellationToken: stoppingToken
        );
    }
}
