using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     Hosts the server's local worker pool backed by <see cref="UnifiedTaskScheduler" />:
///     <list type="bullet">
///         <item>
///             <c>server-local</c> (<c>io.local</c>) — a small weighted pool (default up to 4 slots,
///             max 1 <see cref="TaskSlotPolicy.Heavy" /> sweep, at least 1 reserved light/drain slot)
///             that runs file/DB tasks including <c>RenameUpscaledChaptersSeriesTask</c>,
///             <c>ApplySplitsTask</c>, <c>RenameMangaTask</c>, <c>DeleteMangaTask</c>,
///             <c>MergeMangaTask</c>, sweeps, and DAG prepare/commit steps.
///         </item>
///         <item>
///             <c>local-gpu-0</c> (<c>ml.upscale</c>, <c>ml.split-detect</c>, <c>detector:vN</c>) —
///             registered only when <see cref="UpscalerConfig.RemoteOnly" /> is <c>false</c>. Obeys
///             server quiet hours without blocking <c>server-local</c> or remote workers.
///         </item>
///     </list>
/// </summary>
public sealed class LocalWorkerHost(
    UnifiedTaskScheduler scheduler,
    IServiceScopeFactory scopeFactory,
    IOptions<UpscalerConfig> upscalerConfig,
    ILogger<LocalWorkerHost> logger,
    IQuietHoursGate? quietHours = null
) : BackgroundService
{
    public const string LocalIoGroupId = "server-local";
    public const string LocalGpuGroupId = "local-gpu-0";
    public const string LocalGpuWorkerId = "local-gpu-0";

    private readonly List<WorkerRegistration> _registeredWorkers = [];

    /// <summary>Computes a conservative local IO pool size to avoid disk/SQLite thrashing.</summary>
    public static int ResolveLocalIoCapacity(int processorCount) =>
        Math.Clamp(processorCount / 2, 2, 4);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scheduler.ReconcileStartupAsync(stoppingToken).ConfigureAwait(false);

        int ioCapacity = ResolveLocalIoCapacity(Environment.ProcessorCount);
        var loops = new List<Task>();

        for (int i = 0; i < ioCapacity; i++)
        {
            var ioWorker = new WorkerRegistration
            {
                WorkerId = $"local-io-{i}",
                GroupId = LocalIoGroupId,
                Kind = WorkerKind.Local,
                DisplayName = $"Local IO #{i + 1}",
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.LocalIo,
                },
                GroupCapacity = ioCapacity,
                MaxHeavyInGroup = 1,
                ReservedLightSlotsInGroup = 1,
                ObeysQuietHours = false,
                LeaseDuration = TimeSpan.FromHours(24),
            };
            _registeredWorkers.Add(ioWorker);
            scheduler.RegisterWorker(ioWorker);
            loops.Add(RunWorkerLoopAsync(ioWorker, stoppingToken));
        }

        if (!upscalerConfig.Value.RemoteOnly)
        {
            var gpuWorker = new WorkerRegistration
            {
                WorkerId = LocalGpuWorkerId,
                GroupId = LocalGpuGroupId,
                Kind = WorkerKind.Local,
                DisplayName = "Local GPU",
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.MlUpscale,
                    TaskCapabilities.MlSplitDetect,
                    TaskCapabilities.DetectorVersion(
                        SplitDetectionService.CURRENT_DETECTOR_VERSION
                    ),
                },
                GroupCapacity = 1,
                MaxHeavyInGroup = 1,
                ReservedLightSlotsInGroup = 0,
                ObeysQuietHours = true,
                LeaseDuration = TimeSpan.FromHours(24),
            };
            _registeredWorkers.Add(gpuWorker);
            scheduler.RegisterWorker(gpuWorker);
            loops.Add(RunWorkerLoopAsync(gpuWorker, stoppingToken));
        }

        // Periodic lease reaper for remote workers whose heartbeats stop.
        loops.Add(RunReaperLoopAsync(stoppingToken));

        try
        {
            await Task.WhenAll(loops).ConfigureAwait(false);
        }
        finally
        {
            foreach (WorkerRegistration worker in _registeredWorkers)
            {
                scheduler.UnregisterWorker(worker.WorkerId);
            }

            _registeredWorkers.Clear();
        }
    }

    private async Task RunWorkerLoopAsync(
        WorkerRegistration worker,
        CancellationToken stoppingToken
    )
    {
        bool quietLogged = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (worker.ObeysQuietHours && quietHours is { Current.IsQuiet: true } quiet)
                {
                    if (!quietLogged)
                    {
                        quietLogged = true;
                        logger.LogInformation(
                            "Worker {WorkerId} paused by quiet hours.",
                            worker.WorkerId
                        );
                    }

                    await quietHours.WaitUntilNotQuietAsync(stoppingToken).ConfigureAwait(false);
                    if (quietLogged)
                    {
                        quietLogged = false;
                        logger.LogInformation(
                            "Worker {WorkerId} resumed after quiet hours.",
                            worker.WorkerId
                        );
                    }

                    continue;
                }

                ClaimedTaskLease? lease = await scheduler
                    .WaitAndClaimForWorkerAsync(worker.WorkerId, stoppingToken)
                    .ConfigureAwait(false);
                if (lease is null)
                {
                    continue;
                }

                await ExecuteLeaseAsync(lease, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Worker loop {WorkerId} hit an unexpected error.",
                    worker.WorkerId
                );
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ExecuteLeaseAsync(ClaimedTaskLease lease, CancellationToken stoppingToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            lease.CancellationToken
        );
        using IServiceScope scope = scopeFactory.CreateScope();
        using IDisposable execContext = TaskExecutionContext.Begin(lease.ExecutionScope);

        try
        {
            TaskOutcome outcome = await scheduler
                .Handlers.ExecuteAsync(
                    lease.Task.Data,
                    lease.ExecutionScope,
                    scope.ServiceProvider,
                    linkedCts.Token
                )
                .ConfigureAwait(false);

            await scheduler
                .CompleteAsync(lease.Task.Id, outcome, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            bool requeue =
                stoppingToken.IsCancellationRequested
                || lease.CancellationReason == TaskCancellationReason.Shutdown
                || lease.CancellationReason == TaskCancellationReason.Preempted;
            logger.LogInformation(
                "Task {TaskId} ({TaskType}) canceled (requeue={Requeue}, reason={Reason}).",
                lease.Task.Id,
                lease.Task.TaskType,
                requeue,
                lease.CancellationReason
            );
            await scheduler
                .CancelFinishedAsync(lease.Task.Id, requeue, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Task {TaskId} ({TaskType}) failed on worker {WorkerId}.",
                lease.Task.Id,
                lease.Task.TaskType,
                lease.Worker.WorkerId
            );
            await scheduler
                .FailAsync(
                    lease.Task.Id,
                    ex.Message,
                    isInfrastructureRecovery: false,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
    }

    private async Task RunReaperLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await scheduler.ReapExpiredLeasesAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Expired lease reaper failed; retrying next tick.");
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
