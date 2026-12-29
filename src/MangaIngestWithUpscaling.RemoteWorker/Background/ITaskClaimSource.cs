using Grpc.Core;
using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.RemoteWorker.Configuration;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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

    /// <summary>
    /// Notifies the server that this worker is disconnecting gracefully so leased tasks can be
    /// released immediately and the worker is marked offline without waiting for heartbeat expiry.
    /// </summary>
    Task<bool> DisconnectAsync(string reason, CancellationToken cancellationToken) =>
        Task.FromResult(false);
}

/// <summary>
/// <see cref="ITaskClaimSource" /> over the generated gRPC client. Always calls
/// <c>RequestUpscaleTaskWithHint</c> with no unhinted fallback.
/// </summary>
public sealed class GrpcTaskClaimSource(
    UpscalingService.UpscalingServiceClient client,
    IEngineIdentityProvider? engineIdentityProvider,
    IOptions<WorkerConfig>? workerConfig = null,
    IOptions<UpscalerConfig>? upscalerConfig = null,
    ControlGrpcClient? controlClient = null,
    ILogger<GrpcTaskClaimSource>? logger = null
) : ITaskClaimSource
{
    public GrpcTaskClaimSource(UpscalingService.UpscalingServiceClient client)
        : this(client, null, null, null, null, null) { }

    public async Task<UpscaleTaskDelegationResponse> RequestTaskWithHintAsync(
        CancellationToken stoppingToken
    )
    {
        var claimClient = controlClient?.Client ?? client;
        string workerId = workerConfig?.Value.ResolveWorkerId() ?? Environment.MachineName;
        var req = new RequestTaskRequest
        {
            Prefetch = true,
            WorkerId = workerId,
            GroupId = $"remote:{workerId}",
            SlotCount = 1,
            PrefetchCapacity = (workerConfig?.Value.EnableCrossChapterPrefetch ?? true) ? 1 : 0,
            IsEphemeral = workerConfig?.Value.IsEphemeral ?? false,
            DisplayName = Environment.MachineName,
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
        foreach (
            ModelArchitecture arch in ModelArchitecturePreference.Resolve(
                upscalerConfig?.Value.PreferredModelArchitectures
            )
        )
        {
            req.Capabilities.Add($"model:{arch.ToString().ToLowerInvariant()}");
        }
        return await claimClient.RequestUpscaleTaskWithHintAsync(
            req,
            deadline: DateTime.UtcNow.AddSeconds(15),
            cancellationToken: stoppingToken
        );
    }

    public async Task<bool> DisconnectAsync(string reason, CancellationToken cancellationToken)
    {
        var claimClient = controlClient?.Client ?? client;
        string workerId = workerConfig?.Value.ResolveWorkerId() ?? Environment.MachineName;
        using var deadlineCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var linkedCts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineCts.Token)
            : null;
        CancellationToken callToken = linkedCts?.Token ?? deadlineCts.Token;

        try
        {
            DisconnectWorkerResponse response = await claimClient.DisconnectWorkerAsync(
                new DisconnectWorkerRequest { WorkerId = workerId, Reason = reason },
                deadline: DateTime.UtcNow.AddSeconds(3),
                cancellationToken: callToken
            );
            return response.Acknowledged;
        }
        catch (RpcException ex)
            when (ex.StatusCode
                    is StatusCode.Unimplemented
                        or StatusCode.DeadlineExceeded
                        or StatusCode.Cancelled
            )
        {
            logger?.LogDebug(
                "DisconnectWorker RPC did not complete ({StatusCode}); relying on heartbeat expiry.",
                ex.StatusCode
            );
            return false;
        }
        catch (OperationCanceledException)
        {
            logger?.LogDebug("DisconnectWorker notification timed out or was cancelled.");
            return false;
        }
        catch (RpcException ex)
        {
            logger?.LogWarning(
                ex,
                "Failed to notify server of worker disconnect ({StatusCode}); relying on heartbeat expiry.",
                ex.StatusCode
            );
            return false;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Failed to notify server of worker disconnect; relying on heartbeat expiry."
            );
            return false;
        }
    }
}
