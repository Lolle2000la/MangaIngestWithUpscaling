using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Auth;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Api.Upscaling;

[Authorize(Policy = ApiKeyPolicies.WorkerUpscale)]
public partial class UpscalingDistributionService(
    DistributedUpscaleTaskProcessor taskProcessor,
    ApplicationDbContext dbContext,
    IDeletionMarkerQuery deletionMarkers,
    IFileSystem fileSystem,
    IChapterChangedNotifier chapterChangedNotifier,
    ISplitProcessingService splitProcessingService,
    IPageSpoolStore pageStreamSpool,
    PageContextCache pageContextCache,
    IUpscalerJsonHandlingService upscalerJsonHandlingService,
    IMetadataHandlingService metadataHandling,
    IImageResizeService imageResizeService,
    IOptions<UpscalerConfig> upscalerConfig,
    IChapterUpscaleMetadataService chapterUpscaleMetadataService,
    IChapterUpscaleSyncService chapterUpscaleSyncService,
    ILogger<UpscalingDistributionService> logger,
    UnifiedTaskScheduler taskScheduler,
    JobStagingStore jobStagingStore,
    WorkerSettingsService? workerSettings = null,
    IServiceScopeFactory? scopeFactory = null,
    IHostApplicationLifetime? hostLifetime = null,
    IOriginalArchiveIndexCache? originalArchiveIndexCache = null
) : UpscalingService.UpscalingServiceBase
{
    private readonly ILogger<UpscalingDistributionService> _logger = logger;
    private readonly UpscalerConfig _upscalerConfig = upscalerConfig.Value;
    private readonly IDeletionMarkerQuery _deletionMarkers = deletionMarkers;
    private readonly IOriginalArchiveIndexCache? _originalArchiveIndexCache =
        originalArchiveIndexCache;
    private readonly PageStreamFinalizer _pageStreamFinalizer = new(pageStreamSpool, logger);

    private Task<OriginalArchiveIndex> LoadOriginalsForLibraryAsync(
        Library targetLibrary,
        CancellationToken cancellationToken
    ) =>
        _originalArchiveIndexCache is not null
            ? _originalArchiveIndexCache.GetOrLoadAsync(dbContext, targetLibrary, cancellationToken)
            : OriginalArchiveIndex.LoadForLibraryAsync(dbContext, targetLibrary, cancellationToken);

    public override async Task<CheckConnectionResponse> CheckConnection(
        CheckConnectionRequest request,
        ServerCallContext context
    )
    {
        // Validate the worker's version against this server's range. An old worker that still sends
        // the former Empty request arrives as version 0, so it is rejected here with a clear message
        // instead of failing with an opaque Unimplemented on every removed RPC.
        if (
            !UpscalingProtocolVersion.IsCompatible(
                request.ProtocolVersion,
                request.MinSupportedProtocolVersion
            )
        )
        {
            _logger.LogWarning(
                "Rejecting a worker speaking upscaling protocol version {WorkerVersion} (range {WorkerMin}-{WorkerMax}; this server supports {Min}-{Max}).",
                request.ProtocolVersion,
                request.MinSupportedProtocolVersion,
                request.ProtocolVersion,
                UpscalingProtocolVersion.MinSupported,
                UpscalingProtocolVersion.Current
            );
            context.Status = new Status(
                StatusCode.FailedPrecondition,
                $"Incompatible upscaling protocol version {request.ProtocolVersion}; this server supports {UpscalingProtocolVersion.MinSupported}-{UpscalingProtocolVersion.Current}. Upgrade the worker and server together."
            );
            return new CheckConnectionResponse
            {
                Message = "Incompatible upscaling protocol version",
                Success = false,
                ProtocolVersion = UpscalingProtocolVersion.Current,
                MinSupportedProtocolVersion = UpscalingProtocolVersion.MinSupported,
                Capabilities = (int)UpscalingCapabilities.Supported,
            };
        }

        // The worker's request capabilities are informational (0 is a legacy worker that advertises
        // nothing); the server advertises its own supported set so the worker can use the
        // intersection. Version compatibility above is unchanged.
        var response = new CheckConnectionResponse
        {
            Message = "Connection established",
            Success = true,
            ProtocolVersion = UpscalingProtocolVersion.Current,
            MinSupportedProtocolVersion = UpscalingProtocolVersion.MinSupported,
            Capabilities = (int)UpscalingCapabilities.Supported,
        };

        // Register worker metadata & fine-grained capabilities when advertised.
        if (request.HasWorkerId && !string.IsNullOrWhiteSpace(request.WorkerId))
        {
            bool isEphemeral = request.HasIsEphemeral && request.IsEphemeral;
            string? displayName = request.HasDisplayName ? request.DisplayName : null;

            RegisterRemoteWorker(
                taskScheduler,
                request.WorkerId,
                request.HasGroupId ? request.GroupId : null,
                request.CapabilityTokens,
                request.HasEngineIdentity ? request.EngineIdentity : null,
                request.HasSlotCount ? request.SlotCount : 1,
                isEphemeral,
                displayName,
                workerSettings
            );

            if (workerSettings is not null)
            {
                await workerSettings.EnsureLoadedAsync(context.CancellationToken);
                await workerSettings.RecordWorkerHeartbeatAsync(
                    request.WorkerId,
                    displayName,
                    isEphemeral,
                    context.CancellationToken
                );
                (string json, string hash) = workerSettings.BuildEffectiveSettingsPayload(
                    request.WorkerId
                );
                response.WorkerSettingsJson = json;
                response.WorkerSettingsHash = hash;
                ApplyWorkerRuntimePolicy(taskScheduler, request.WorkerId, workerSettings);
            }
        }

        context.Status = new Status(StatusCode.OK, "Connection established");
        return response;
    }

    // New method that accepts hints in the request (e.g., prefetch) without relying on headers
    public override async Task<UpscaleTaskDelegationResponse> RequestUpscaleTaskWithHint(
        RequestTaskRequest request,
        ServerCallContext context
    )
    {
        if (request.HasPrefetch && request.Prefetch)
        {
            _logger.LogDebug("RequestUpscaleTaskWithHint called with prefetch=true");
        }

        if (string.IsNullOrWhiteSpace(request.WorkerId))
        {
            context.Status = new Status(StatusCode.InvalidArgument, "WorkerId is required.");
            return new UpscaleTaskDelegationResponse { TaskId = -1, UpscalerProfile = null };
        }

        bool isEphemeral = request.HasIsEphemeral && request.IsEphemeral;
        string? displayName = request.HasDisplayName ? request.DisplayName : null;
        int prefetchCapacity = request.HasPrefetchCapacity ? request.PrefetchCapacity : 0;

        RegisterRemoteWorker(
            taskScheduler,
            request.WorkerId,
            request.HasGroupId ? request.GroupId : null,
            request.Capabilities,
            request.HasEngineIdentity ? request.EngineIdentity : null,
            request.HasSlotCount ? request.SlotCount : 1,
            isEphemeral,
            displayName,
            workerSettings,
            prefetchCapacity
        );

        if (workerSettings is not null)
        {
            await workerSettings.EnsureLoadedAsync(context.CancellationToken);
            await workerSettings.RecordWorkerHeartbeatAsync(
                request.WorkerId,
                displayName,
                isEphemeral,
                context.CancellationToken
            );
            ApplyWorkerRuntimePolicy(taskScheduler, request.WorkerId, workerSettings);
        }

        bool allowPrefetch = !request.HasPrefetch || request.Prefetch;
        PersistedTask? task = await taskProcessor.GetTaskForWorkerAsync(
            request.WorkerId,
            context.CancellationToken,
            allowPrefetch
        );
        if (task == null)
        {
            context.Status = new Status(StatusCode.NotFound, "No tasks available");
            return new UpscaleTaskDelegationResponse { TaskId = -1, UpscalerProfile = null };
        }

        bool isPrefetch = taskScheduler.IsTaskPrefetch(task.Id);

        // Handle UpscalePagesTask and DetectSplitCandidatesTask
        int upscalerProfileId;
        if (task.Data is UpscalePagesTask upscalePagesTask)
        {
            upscalerProfileId = upscalePagesTask.UpscalerProfileId;
        }
        else if (task.Data is DetectSplitCandidatesTask)
        {
            return new UpscaleTaskDelegationResponse
            {
                TaskId = task.Id,
                TaskType = TaskType.SplitDetection,
                IsPrefetch = isPrefetch,
            };
        }
        else
        {
            context.Status = new Status(StatusCode.InvalidArgument, "Invalid task type");
            return await FailUndeliverableClaimedTaskAsync(
                task,
                $"A task of type {task.Data.GetType().Name} cannot be delegated to a remote worker."
            );
        }

        Shared.Data.LibraryManagement.UpscalerProfile? upscalerProfile = await dbContext
            .UpscalerProfiles.IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == upscalerProfileId);

        if (upscalerProfile == null)
        {
            context.Status = new Status(StatusCode.NotFound, "Upscaler profile not found");
            return await FailUndeliverableClaimedTaskAsync(
                task,
                $"The upscaler profile {upscalerProfileId} no longer exists."
            );
        }

        var response = new UpscaleTaskDelegationResponse
        {
            TaskId = task.Id,
            UpscalerProfile = ToProtoProfile(upscalerProfile),
            IsPrefetch = isPrefetch,
        };

        return response;
    }

    /// <summary>
    ///     Fails a task that <see cref="DistributedUpscaleTaskProcessor.GetTaskForWorkerAsync" /> already claimed but
    ///     that cannot be delegated to a worker. The claim transitioned the row to Processing with no
    ///     worker heartbeat, so answering "no task" (<c>TaskId = -1</c>) without failing it would let
    ///     the dead-task reaper requeue it forever without ever consuming its retry budget: the task
    ///     would never complete, never fail and never surface. Failing it here makes the failure
    ///     terminal (after the task's normal <c>RetryFor</c> budget) and visible instead.
    /// </summary>
    private async Task<UpscaleTaskDelegationResponse> FailUndeliverableClaimedTaskAsync(
        PersistedTask task,
        string reason
    )
    {
        _logger.LogError(
            "Failing claimed task {TaskId} because it cannot be delegated: {Reason}",
            task.Id,
            reason
        );
        await taskProcessor.TaskFailed(task.Id, reason);
        return new UpscaleTaskDelegationResponse { TaskId = -1, UpscalerProfile = null };
    }

    public override Task<KeepAliveResponse> KeepAlive(
        KeepAliveRequest request,
        ServerCallContext context
    )
    {
        if (taskProcessor.KeepAlive(request.TaskId))
        {
            if (
                (request.HasPrefetch && request.Prefetch)
                || context.RequestHeaders.Any(h =>
                    string.Equals(h.Key, "x-prefetch", StringComparison.OrdinalIgnoreCase)
                    && h.Value == "1"
                )
            )
            {
                _logger.LogDebug("KeepAlive received for prefetched task {taskId}", request.TaskId);
            }

            // Backward-compatible: update progress if fields are provided (proto3 optional)
            bool hasAny =
                request.HasTotal
                || request.HasCurrent
                || request.HasStatusMessage
                || request.HasPhase;
            if (hasAny)
            {
                taskProcessor.ApplyProgress(
                    request.TaskId,
                    request.HasTotal ? request.Total : null,
                    request.HasCurrent ? request.Current : null,
                    request.HasStatusMessage ? request.StatusMessage : null,
                    request.HasPhase ? request.Phase : null
                );
            }

            var response = new KeepAliveResponse { IsAlive = true };
            if (workerSettings is not null)
            {
                string? workerId = taskScheduler.GetAssignedWorkerId(request.TaskId);
                if (!string.IsNullOrWhiteSpace(workerId))
                {
                    response.PauseRequested = workerSettings.IsPauseRequested(workerId);
                    (string json, string hash) = workerSettings.BuildEffectiveSettingsPayload(
                        workerId
                    );
                    response.WorkerSettingsJson = json;
                    response.WorkerSettingsHash = hash;
                }
            }

            return Task.FromResult(response);
        }
        else
        {
            context.Status = new Status(StatusCode.NotFound, "Task not found or cancelled");
            return Task.FromResult(new KeepAliveResponse { IsAlive = false });
        }
    }

    public override async Task<Empty> ReportTaskFailed(
        ReportTaskFailedRequest request,
        ServerCallContext context
    )
    {
        await taskProcessor.TaskFailed(request.TaskId, request.ErrorMessage);
        return new Empty();
    }

    public override async Task<Empty> ReleaseTask(
        ReleaseTaskRequest request,
        ServerCallContext context
    )
    {
        await taskScheduler.ReleaseTaskForPauseAsync(
            request.TaskId,
            request.HasReason ? request.Reason : "Paused by worker",
            context.CancellationToken,
            request.HasWorkerId ? request.WorkerId : null
        );
        return new Empty();
    }

    public override async Task<DisconnectWorkerResponse> DisconnectWorker(
        DisconnectWorkerRequest request,
        ServerCallContext context
    )
    {
        if (string.IsNullOrWhiteSpace(request.WorkerId))
        {
            context.Status = new Status(StatusCode.InvalidArgument, "WorkerId is required.");
            return new DisconnectWorkerResponse { Acknowledged = false, ReleasedTasks = 0 };
        }

        string reason = SanitizeDisconnectReason(request.HasReason ? request.Reason : null);

        IReadOnlyList<int> releasedTaskIds;
        try
        {
            releasedTaskIds = await taskScheduler.DisconnectWorkerAsync(
                request.WorkerId,
                $"Worker disconnected ({reason})",
                context.CancellationToken,
                onTaskReleased: (taskId, attempt) =>
                    taskProcessor.RemoveFromRunningTasks(taskId, request.WorkerId, attempt)
            );
        }
        catch (UnifiedTaskScheduler.NonRemoteWorkerException ex)
        {
            context.Status = new Status(StatusCode.InvalidArgument, ex.Message);
            return new DisconnectWorkerResponse { Acknowledged = false, ReleasedTasks = 0 };
        }

        _logger.LogInformation(
            "Worker {WorkerId} disconnected gracefully ({Reason}); released {ReleasedTasks} task(s).",
            request.WorkerId,
            reason,
            releasedTaskIds.Count
        );

        return new DisconnectWorkerResponse
        {
            Acknowledged = true,
            ReleasedTasks = releasedTaskIds.Count,
        };
    }

    private static string SanitizeDisconnectReason(string? rawReason) =>
        rawReason?.Trim() switch
        {
            "shutdown" => "shutdown",
            "idle_shutdown" => "idle_shutdown",
            "disconnect" => "disconnect",
            _ => "disconnect",
        };

    private static void ApplyWorkerRuntimePolicy(
        UnifiedTaskScheduler scheduler,
        string workerId,
        WorkerSettingsService workerSettings
    )
    {
        bool isPaused = workerSettings.IsPauseRequested(workerId);
        IReadOnlySet<string> disabledCapabilities = workerSettings.GetDisabledCapabilities(
            workerId
        );
        QuietHoursConfig? quietHoursOverride = workerSettings.GetQuietHoursOverride(workerId);
        bool manualJobsBypassQuietHours =
            workerSettings.GlobalManualJobsBypassQuietHours
            || (workerSettings.TryGetWorkerSettings(workerId)?.ManualJobsBypassQuietHours ?? false);
        scheduler.UpdateWorkerRuntimePolicy(
            workerId,
            isPaused,
            disabledCapabilities: disabledCapabilities,
            manualJobsBypassQuietHours: manualJobsBypassQuietHours,
            quietHoursOverride: quietHoursOverride
        );
    }

    private static void RegisterRemoteWorker(
        UnifiedTaskScheduler scheduler,
        string workerId,
        string? groupId,
        IEnumerable<string> advertisedCapabilities,
        string? engineIdentity,
        int slotCount,
        bool isEphemeral = false,
        string? displayName = null,
        WorkerSettingsService? workerSettings = null,
        int prefetchCapacity = 0
    )
    {
        var caps = new HashSet<string>(
            advertisedCapabilities.Where(c => !string.IsNullOrWhiteSpace(c)),
            StringComparer.Ordinal
        );
        if (caps.Count == 0)
        {
            caps.Add(TaskCapabilities.MlUpscale);
            caps.Add(TaskCapabilities.MlSplitDetect);
        }

        int capacity = Math.Max(1, slotCount);
        int normalizedPrefetchCapacity = Math.Max(0, prefetchCapacity);
        scheduler.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = workerId,
                GroupId = string.IsNullOrWhiteSpace(groupId) ? $"remote:{workerId}" : groupId,
                Kind = WorkerKind.Remote,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? workerId : displayName,
                IsEphemeral = isEphemeral,
                IsPaused = workerSettings?.IsPauseRequested(workerId) ?? false,
                Capabilities = caps,
                GroupCapacity = capacity,
                MaxHeavyInGroup = capacity,
                ReservedLightSlotsInGroup = 0,
                PrefetchCapacity = normalizedPrefetchCapacity,
                ObeysQuietHours = false,
                EngineIdentity = string.IsNullOrWhiteSpace(engineIdentity) ? null : engineIdentity,
                LeaseDuration = TimeSpan.FromMinutes(1),
            }
        );
        scheduler.UnregisterStaleWorkers(TimeSpan.FromMinutes(5));
    }
}
