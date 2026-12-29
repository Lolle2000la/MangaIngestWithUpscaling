using System.Globalization;
using System.Threading.Channels;
using Grpc.Core;
using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.RemoteWorker.Configuration;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Options;
using CompressionFormat = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.CompressionFormat;
using ScaleFactor = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.ScaleFactor;
using UpscalerMethod = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerMethod;
using UpscalerProfile = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerProfile;

namespace MangaIngestWithUpscaling.RemoteWorker.Background;

/// <summary>
/// Claims tasks from the server and runs each one as a page stream. The worker only speaks the
/// page-streaming protocol: upscale, repair and split-detection tasks are streamed page by page and
/// assembled server-side. Whole-CBZ transfers are no longer supported.
/// </summary>
public class RemoteTaskProcessor(
    IServiceScopeFactory serviceScopeFactory,
    WorkerRuntimeSettingsState? runtimeSettings = null,
    IOptions<WorkerConfig>? workerConfig = null,
    IdleShutdownCoordinator? idleShutdown = null,
    IHostApplicationLifetime? appLifetime = null
) : BackgroundService
{
    private readonly SoftFailureTracker _softFailures = new();
    private readonly KeepAlivePump _keepAlivePump = new(serviceScopeFactory);

    private int _streamingTaskIdValue = -1;
    private int _prefetchedTaskIdValue = -1;

    /// <summary>
    /// Id of the task the streaming loop is currently processing, or <c>null</c>. Used to avoid
    /// re-claiming the in-flight task and to time the next claim.
    /// </summary>
    private int? StreamingTaskId
    {
        get
        {
            int value = Volatile.Read(ref _streamingTaskIdValue);
            return value < 0 ? null : value;
        }
        set => Volatile.Write(ref _streamingTaskIdValue, value ?? -1);
    }

    private int? PrefetchedTaskId
    {
        get
        {
            int value = Volatile.Read(ref _prefetchedTaskIdValue);
            return value < 0 ? null : value;
        }
        set => Volatile.Write(ref _prefetchedTaskIdValue, value ?? -1);
    }

    private Channel<bool>? _fetchSignals;
    private Channel<StreamingItem>? _toStream;

    // Whether the current quiet-hours pause episode has been announced, so it is logged once on entry
    // and once on exit rather than on every fetch tick.
    private bool _quietHoursPaused;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<RemoteTaskProcessor>>();

        logger.LogInformation("Successfully connected to server and waiting for work.");

        bool prefetchEnabled = workerConfig?.Value.EnableCrossChapterPrefetch ?? true;
        _toStream = Channel.CreateBounded<StreamingItem>(
            new BoundedChannelOptions(prefetchEnabled ? 2 : 1)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            }
        );
        _fetchSignals = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            }
        );

        _fetchSignals.Writer.TryWrite(true);

        Task fetchTask = FetchLoop(stoppingToken);
        Task streamingTask = StreamingLoop(stoppingToken);

        try
        {
            await Task.WhenAll(fetchTask, streamingTask);
        }
        finally
        {
            await NotifyDisconnectAsync(logger);
        }
    }

    private async Task NotifyDisconnectAsync(ILogger<RemoteTaskProcessor> logger)
    {
        string reason = idleShutdown?.WasTriggered == true ? "idle_shutdown" : "shutdown";
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var claimSource = scope.ServiceProvider.GetService<ITaskClaimSource>();
            if (claimSource is null)
            {
                return;
            }

            if (await claimSource.DisconnectAsync(reason, CancellationToken.None))
            {
                logger.LogInformation("Notified server of worker disconnect ({Reason}).", reason);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to notify server of worker disconnect ({Reason}).", reason);
        }
    }

    private static bool IsTransient(StatusCode code) =>
        code
            is StatusCode.Unavailable
                or StatusCode.DeadlineExceeded
                or StatusCode.Cancelled
                // Unimplemented is a version-skew signal (a removed/changed RPC), not a deterministic
                // failure: treat it as transient so it does not burn the retry budget.
                or StatusCode.Unimplemented
                // Aborted/ResourceExhausted are retryable transport/backpressure conditions, and
                // Unknown is what an unhandled server-side exception produces — treating it as
                // transient avoids turning a recoverable handler error into spool deletion.
                or StatusCode.Aborted
                or StatusCode.ResourceExhausted
                or StatusCode.Unknown;

    /// <summary>
    /// Classifies a page-streaming failure. The whole exception chain is inspected, not just the
    /// innermost: grpc-dotnet keeps the transport error in <see cref="Exception.InnerException"/>, so
    /// <see cref="Exception.GetBaseException"/> would return (for example) a SocketException and miss
    /// the <see cref="RpcException"/> carrying the status code. A restart or transient signal anywhere
    /// in the chain wins over a permanent classification.
    /// </summary>
    public static StreamingFailureKind ClassifyStreamingFailure(Exception ex)
    {
        foreach (Exception current in ExceptionChain.Enumerate(ex))
        {
            if (current is PageStreamRestartException)
            {
                return StreamingFailureKind.Restart;
            }

            if (current is TimeoutException)
            {
                // A wedged/hung worker (a cold model load or a transient CUDA stall past the scaled
                // inactivity timeout) is as recoverable as a crash: respawn and resume rather than
                // discarding the already-upscaled pages.
                return StreamingFailureKind.Transient;
            }

            if (current is NonFiniteModelOutputException or ObjectDisposedException)
            {
                // Both the detector and the upscaler path deliver these here instead of reporting a
                // per-page error, precisely so the spool survives: a non-finite output is a
                // mis-executing provider that a freshly built session can change (the detector has no
                // second model to fall back to, and the upscaler's candidate loop rethrows it once
                // every candidate produced one), and an ObjectDisposedException is a shutdown or an
                // eviction racing the page. MangaJaNaiWorkerClient.IsInfrastructureFailure lets them
                // out of the per-page catch for the same reason. Without a case here the chain falls
                // through to Permanent, the server clears the spool and fails the task — which would
                // defeat both paths' rethrow.
                return StreamingFailureKind.Transient;
            }

            if (current is IOException or UnauthorizedAccessException)
            {
                // A local I/O failure (computing the engine identity, reading a fetched page, or
                // writing an upload) is transient: requeue with the spool intact rather than dropping
                // it. A deterministic server rejection is thrown as InvalidOperationException.
                return StreamingFailureKind.Transient;
            }

            // A device or host memory failure. The engine rethrows this with its original type when
            // every candidate model failed transiently, so without this case a memory-pressure blip
            // would be classified Permanent and drop the spool — the already-upscaled pages included.
            if (
                MangaIngestWithUpscaling.Shared.Services.Upscaling.OnnxTiler.IsMemoryException(
                    current
                )
            )
            {
                return StreamingFailureKind.Transient;
            }

            if (current is RpcException rpc)
            {
                // The server signals "the chapter/profile/engine changed, restart" with
                // FailedPrecondition (e.g. GetPages after a manifest). That is a restart, not a
                // failure.
                if (rpc.StatusCode == StatusCode.FailedPrecondition)
                {
                    return StreamingFailureKind.Restart;
                }

                if (IsTransient(rpc.StatusCode))
                {
                    return StreamingFailureKind.Transient;
                }
            }
        }

        return StreamingFailureKind.Permanent;
    }

    /// <summary>
    /// The shared disposition a failure kind maps to: a <see cref="StreamingFailureKind.Permanent"/>
    /// failure is terminal (the server clears the spool), while a transient or restart failure is a
    /// retry that preserves it. This is the worker-side counterpart of the server's wire
    /// <c>terminal</c> flag, so the two cannot drift.
    /// </summary>
    public static PageStreamDisposition ToDisposition(StreamingFailureKind kind) =>
        kind == StreamingFailureKind.Permanent
            ? PageStreamDisposition.Terminal
            : PageStreamDisposition.Retry;

    /// <summary>Classifies a page-streaming failure into the shared disposition.</summary>
    public static PageStreamDisposition ClassifyStreamingDisposition(Exception ex) =>
        ToDisposition(ClassifyStreamingFailure(ex));

    /// <summary>
    ///     True when any exception in the chain reports an RPC the server does not implement, which is how a
    ///     worker meets a server from the other side of the upgrade cutover.
    /// </summary>
    private static bool CarriesUnimplemented(Exception ex) =>
        ExceptionChain.Contains(ex, current =>
            current is RpcException { StatusCode: StatusCode.Unimplemented }
        );

    /// <summary>
    ///     Re-runs the connect-time version handshake and describes an incompatible peer, or returns null
    ///     when the server reports a version this worker can work with — a partially rolled-out server, for
    ///     which retrying is still worthwhile. A handshake that cannot complete at all leaves the original
    ///     failure to speak for itself.
    /// </summary>
    private static async Task<string?> DescribeVersionSkewAsync(
        UpscalingService.UpscalingServiceClient client,
        ILogger logger,
        CancellationToken stoppingToken
    )
    {
        try
        {
            CheckConnectionResponse response = await client.CheckConnectionAsync(
                new CheckConnectionRequest
                {
                    ProtocolVersion = UpscalingProtocolVersion.Current,
                    MinSupportedProtocolVersion = UpscalingProtocolVersion.MinSupported,
                },
                deadline: DateTime.UtcNow.AddSeconds(15),
                cancellationToken: stoppingToken
            );

            if (
                UpscalingProtocolVersion.IsCompatible(
                    response.ProtocolVersion,
                    response.MinSupportedProtocolVersion
                )
            )
            {
                return null;
            }

            return $"it reports protocol {response.ProtocolVersion} (minimum {response.MinSupportedProtocolVersion}) while this worker supports {UpscalingProtocolVersion.MinSupported}-{UpscalingProtocolVersion.Current}";
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.FailedPrecondition)
        {
            return $"it rejected this worker: {ex.Status.Detail}";
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not re-check the protocol version after an Unimplemented failure."
            );
            return null;
        }
    }

    /// <summary>
    /// Surfaces a page-streaming failure. A transient or restart failure is only logged: the worker
    /// lets the keep-alive lapse so the server requeues the task with its spool intact. A permanent
    /// one is reported, which makes the server clear the spool. Extracted from the streaming loop so
    /// the spool-preservation property can be asserted without running the loop.
    ///
    /// <paramref name="consecutiveSoftFailures"/> caps how long a deterministically-failing task can
    /// cycle: the server's dead-task reaper requeues without consuming the retry budget, so a failure
    /// that is permanently bad but classifies soft would otherwise loop forever. Once the cap is
    /// reached the failure is reported (terminal), surfacing the task.
    /// </summary>
    /// <returns>
    /// <see langword="true" /> when the failure was terminalized, so the caller may clear its
    /// soft-failure counter; <see langword="false" /> when the task should be left to requeue —
    /// including a terminal report that could not be delivered, in which case the counter must be
    /// kept so the cap is still reached.
    /// </returns>
    public static async Task<bool> HandleStreamingFailureAsync(
        UpscalingService.UpscalingServiceClient client,
        int taskId,
        Exception ex,
        ILogger logger,
        CancellationToken stoppingToken,
        int consecutiveSoftFailures = 1
    )
    {
        StreamingFailureKind kind = ClassifyStreamingFailure(ex);
        PageStreamDisposition disposition = ToDisposition(kind);

        // A running worker validated the protocol only at startup, so a server from the other side of the
        // upgrade cutover answers with Unimplemented. Ask it again and say what is actually wrong: if the
        // pair is genuinely incompatible, retrying cannot help and letting the task cycle through the
        // soft-failure cap would only fail other chapters in turn.
        string? versionSkew =
            kind == StreamingFailureKind.Transient && CarriesUnimplemented(ex)
                ? await DescribeVersionSkewAsync(client, logger, stoppingToken)
                : null;

        if (versionSkew is not null)
        {
            logger.LogError(
                "Task {TaskId} cannot stream against this server: {Detail}. The worker and server must be upgraded together.",
                taskId,
                versionSkew
            );
        }
        else if (disposition == PageStreamDisposition.Retry)
        {
            int cap = SoftFailureTracker.CapFor(kind);
            if (consecutiveSoftFailures < cap)
            {
                // A transport blip or a non-terminal rejection must not consume the retry budget or
                // drop the spool: reporting a failure makes the server delete the already-upscaled
                // pages. Let the keep-alive lapse instead, so the server requeues the task with the
                // spool intact and the worker resumes from the first missing page.
                logger.LogWarning(
                    ex,
                    "Task {TaskId} was interrupted during page streaming; letting the server requeue it with the spool intact.",
                    taskId
                );
                return false;
            }

            logger.LogError(
                ex,
                "Task {TaskId} failed after {Count} consecutive soft failures; reporting it as terminal.",
                taskId,
                consecutiveSoftFailures
            );
        }
        else
        {
            logger.LogError(ex, "Task {TaskId} failed during page streaming.", taskId);
        }

        try
        {
            string message = versionSkew is null ? ex.Message : $"{ex.Message} ({versionSkew})";
            await client.ReportTaskFailedAsync(
                new ReportTaskFailedRequest { TaskId = taskId, ErrorMessage = message },
                deadline: DateTime.UtcNow.AddSeconds(15),
                cancellationToken: stoppingToken
            );
        }
        catch (Exception rpcEx)
        {
            // The task was not actually terminalized, so report "not handled": the caller keeps the
            // soft-failure counter, and a deterministic failure whose report keeps failing still
            // reaches the cap instead of resetting and cycling forever.
            logger.LogWarning(
                rpcEx,
                "Failed to report page-streaming failure for {TaskId}",
                taskId
            );
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Holds the fetch loop while this worker's quiet-hours window is open, so it issues no new
    ///     task request. A task already being streamed is untouched: this only governs claiming.
    ///     <para>
    ///     Resolved from its own short-lived scope so a multi-hour pause does not keep a scope (and the
    ///     gRPC client it holds) alive for the whole window; only singletons are resolved from it.
    ///     </para>
    /// </summary>
    private async Task<bool> WaitForQuietHoursAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var quietHours = scope.ServiceProvider.GetRequiredService<IQuietHoursGate>();
        var quietHoursOptions = scope.ServiceProvider.GetService<IOptions<QuietHoursConfig>>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<RemoteTaskProcessor>>();

        while (runtimeSettings is not null)
        {
            bool serverPaused = runtimeSettings.IsPauseRequested;
            bool runtimeQuiet =
                !serverPaused
                && runtimeSettings.Current?.ManualJobsBypassQuietHours != true
                && runtimeSettings.IsQuietNow(quietHoursOptions?.Value ?? new QuietHoursConfig());
            if (!serverPaused && !runtimeQuiet)
            {
                break;
            }

            bool pauseIdle = serverPaused
                ? workerConfig?.Value.PauseIdleTimerWhenServerPaused == true
                : workerConfig?.Value.PauseIdleTimerDuringQuietHours == true;
            if (pauseIdle)
            {
                idleShutdown?.ResetIdle();
            }
            else if (await CheckIdleShutdownAsync(logger, stoppingToken))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }

        // When ManualJobsBypassQuietHours is enabled, keep polling the server during quiet hours:
        // the server gates non-manual jobs per worker and returns only Manual jobs.
        if (runtimeSettings?.Current?.ManualJobsBypassQuietHours == true)
        {
            return false;
        }

        // One value: the flag and the resume time come from the same clock read, so the log cannot
        // say "paused until " with no time.
        QuietHoursState state = quietHours.Current;

        if (!state.IsQuiet)
        {
            if (_quietHoursPaused)
            {
                _quietHoursPaused = false;
                logger.LogInformation("Task claiming resumed");
            }

            return false;
        }

        if (!_quietHoursPaused)
        {
            _quietHoursPaused = true;
            if (state.ResumeAtLocal is TimeOnly resume)
            {
                logger.LogInformation(
                    "Task claiming paused by quiet hours until {ResumeTime}",
                    resume.ToString("HH:mm", CultureInfo.InvariantCulture)
                );
            }
            else
            {
                // A schedule that covers every hour has no resume time to name.
                logger.LogInformation("Task claiming paused by quiet hours");
            }
        }

        if (workerConfig?.Value.PauseIdleTimerDuringQuietHours == true)
        {
            idleShutdown?.ResetIdle();
            await quietHours.WaitUntilNotQuietAsync(stoppingToken);
            return false;
        }

        // Check idle shutdown periodically while waiting out quiet hours so rented instances
        // do not keep billing for the entire quiet window unless explicitly opted in.
        while (quietHours.Current.IsQuiet)
        {
            if (await CheckIdleShutdownAsync(logger, stoppingToken))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }

        return false;
    }

    /// <summary>
    /// Reserves tasks from the server and hands them to the streaming loop. Only upscale and
    /// split-detection tasks are delegated to workers.
    /// </summary>
    private async Task FetchLoop(CancellationToken stoppingToken)
    {
        using var dispatcherTimer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        // Warn once per outage, not once per retry tick.
        bool loggedUnavailable = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_fetchSignals is null || _toStream is null)
                {
                    await Task.Delay(200, stoppingToken);
                    continue;
                }

                bool _ = await _fetchSignals.Reader.ReadAsync(stoppingToken);

                // Coalesce signals that arrived while the previous fetch ran. Only this loop reads the
                // channel and it never re-reads while a fetch is in flight, so there is no in-progress
                // state to check here.
                while (_fetchSignals.Reader.TryRead(out _)) { }

                // After the signal read and before anything is claimed: a paused worker must issue no
                // new task request at all. The signal is consumed first on purpose — resuming goes
                // straight on to the claim in this same iteration, and nothing would re-signal the
                // loop. The wait sits before the per-fetch scope so a multi-hour pause does not keep
                // that scope (and its gRPC client) alive.
                if (await WaitForQuietHoursAsync(stoppingToken))
                {
                    return;
                }

                using var scope = serviceScopeFactory.CreateScope();
                var logger = scope.ServiceProvider.GetRequiredService<
                    ILogger<RemoteTaskProcessor>
                >();
                var client =
                    scope.ServiceProvider.GetRequiredService<UpscalingService.UpscalingServiceClient>();
                var controlClient = scope.ServiceProvider.GetService<ControlGrpcClient>()?.Client
                    ?? client;
                var claimSource = scope.ServiceProvider.GetRequiredService<ITaskClaimSource>();

                if (!await _toStream.Writer.WaitToWriteAsync(stoppingToken))
                {
                    continue;
                }

                UpscaleTaskDelegationResponse resp;
                while (true)
                {
                    try
                    {
                        resp = await claimSource.RequestTaskWithHintAsync(stoppingToken);
                        loggedUnavailable = false;
                    }
                    catch (RpcException e)
                        when (e.StatusCode is StatusCode.NotFound or StatusCode.Unavailable)
                    {
                        if (e.StatusCode == StatusCode.Unavailable)
                        {
                            if (workerConfig?.Value.PauseIdleTimerOnUnavailable == true)
                            {
                                idleShutdown?.ResetIdle();
                            }
                            else if (await CheckIdleShutdownAsync(logger, stoppingToken))
                            {
                                return;
                            }

                            if (!loggedUnavailable)
                            {
                                logger.LogWarning(
                                    "Server is currently unavailable; will retry shortly."
                                );
                                loggedUnavailable = true;
                            }
                        }
                        else if (await CheckIdleShutdownAsync(logger, stoppingToken))
                        {
                            return;
                        }

                        await dispatcherTimer.WaitForNextTickAsync(stoppingToken);
                        continue;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (RpcException e)
                        when (stoppingToken.IsCancellationRequested
                            && e.StatusCode == StatusCode.Cancelled
                        )
                    {
                        logger.LogDebug(
                            "Task claim cancelled because the worker is shutting down."
                        );
                        return;
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e, "Failed to request upscale task for prefetch.");
                        throw;
                    }

                    if (StreamingTaskId == resp.TaskId || PrefetchedTaskId == resp.TaskId)
                    {
                        idleShutdown?.ResetIdle();
                        // The server offered the task this worker is already streaming or has
                        // prefetched. Back off on the dispatcher tick, like every other retry path
                        // here: this branch retries an inner loop, so a short fixed delay would hit
                        // the claim RPC several times a second for as long as the server keeps
                        // offering the in-flight task.
                        logger.LogDebug(
                            "FetchLoop: got in-flight task {taskId}; retrying shortly",
                            resp.TaskId
                        );
                        await dispatcherTimer.WaitForNextTickAsync(stoppingToken);
                        continue;
                    }

                    break;
                }

                if (resp is null || resp.TaskId == -1)
                {
                    if (await CheckIdleShutdownAsync(logger, stoppingToken))
                    {
                        return;
                    }

                    await dispatcherTimer.WaitForNextTickAsync(stoppingToken);
                    _fetchSignals.Writer.TryWrite(true);
                    continue;
                }

                int taskId = resp.TaskId;
                idleShutdown?.RecordTaskClaimed();
                logger.LogInformation(
                    "Received task {TaskId} of type {TaskType} from server.",
                    taskId,
                    resp.TaskType
                );

                if (resp.TaskType is not (TaskType.Upscale or TaskType.SplitDetection))
                {
                    // Only upscale and split-detection tasks are delegated to workers. The task was
                    // already claimed by RequestUpscaleTaskWithHint but never gets a keep-alive, so
                    // letting it lapse would make the server requeue and re-delegate it forever
                    // without consuming the retry budget. Report it so the failure is terminal and
                    // user-visible, then back off instead of spinning as fast as the server answers.
                    logger.LogWarning(
                        "Ignoring task {TaskId} of unsupported type {TaskType}.",
                        taskId,
                        resp.TaskType
                    );
                    await HandleStreamingFailureAsync(
                        controlClient,
                        taskId,
                        new InvalidOperationException(
                            $"The worker does not support task type {resp.TaskType}."
                        ),
                        logger,
                        stoppingToken
                    );
                    await dispatcherTimer.WaitForNextTickAsync(stoppingToken);
                    _fetchSignals.Writer.TryWrite(true);
                    continue;
                }

                UpscalerProfile profile;
                try
                {
                    profile = GetProfileFromResponse(resp.UpscalerProfile);
                }
                catch (Exception ex)
                {
                    // An unmappable profile (an unrecognized enum the server mapped to Unspecified) is
                    // deterministic. The task is already claimed and has no keep-alive, so report it as
                    // a terminal failure (like the unsupported-type branch) rather than letting the
                    // reaper requeue it forever without consuming the retry budget.
                    logger.LogError(
                        ex,
                        "Ignoring task {TaskId}: its upscaler profile could not be resolved.",
                        taskId
                    );
                    await HandleStreamingFailureAsync(
                        controlClient,
                        taskId,
                        new InvalidOperationException(
                            $"The upscaler profile for task {taskId} could not be resolved."
                        ),
                        logger,
                        stoppingToken
                    );
                    await dispatcherTimer.WaitForNextTickAsync(stoppingToken);
                    _fetchSignals.Writer.TryWrite(true);
                    continue;
                }

                var keepAliveState = new KeepAliveState();
                var persistentKeepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(
                    stoppingToken
                );
                Task persistentKeepAliveTask = _keepAlivePump.RunAsync(
                    persistentKeepAliveCts,
                    () => taskId,
                    id => new KeepAliveRequest { TaskId = id, Prefetch = true },
                    keepAliveState.MarkTaskGone,
                    onResponse: ka =>
                    {
                        if (!string.IsNullOrEmpty(ka.WorkerSettingsJson))
                        {
                            runtimeSettings?.ApplyServerSettings(
                                ka.WorkerSettingsJson,
                                ka.WorkerSettingsHash
                            );
                        }

                        if (ka.HasPauseRequested && ka.PauseRequested)
                        {
                            keepAliveState.CancelDrain();
                        }
                    }
                );

                // Hand the reserved task to the streaming loop; it owns the keep-alive from here.
                var streaming = new StreamingItem(
                    taskId,
                    resp.TaskType,
                    profile,
                    persistentKeepAliveCts,
                    persistentKeepAliveTask,
                    keepAliveState
                );
                try
                {
                    PrefetchedTaskId = taskId;
                    await _toStream.Writer.WriteAsync(streaming, stoppingToken);
                }
                catch
                {
                    if (PrefetchedTaskId == taskId)
                    {
                        PrefetchedTaskId = null;
                    }
                    await persistentKeepAliveCts.CancelAsync();
                    try
                    {
                        await persistentKeepAliveTask;
                    }
                    catch (Exception ex)
                    {
                        // A fault in the pump means the task stopped receiving keep-alives; surface it
                        // rather than swallowing it silently.
                        logger.LogDebug(ex, "The keep-alive task for {TaskId} faulted.", taskId);
                    }
                    persistentKeepAliveCts.Dispose();
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (RpcException ex)
                when (stoppingToken.IsCancellationRequested && ex.StatusCode == StatusCode.Cancelled
                )
            {
                break;
            }
            catch (Exception ex)
            {
                _fetchSignals!.Writer.TryWrite(false);
                // Resolve a logger here: the per-iteration scope logger is declared inside the try and
                // is not in scope in the catch. Without this the cause of a failing fetch is invisible.
                bool shouldStop = false;
                using (var scope = serviceScopeFactory.CreateScope())
                {
                    var logger = scope.ServiceProvider.GetRequiredService<
                        ILogger<RemoteTaskProcessor>
                    >();
                    if (workerConfig?.Value.PauseIdleTimerOnUnavailable == true)
                    {
                        idleShutdown?.ResetIdle();
                    }
                    else
                    {
                        shouldStop = await CheckIdleShutdownAsync(logger, stoppingToken);
                    }

                    if (!shouldStop)
                    {
                        logger.LogError(ex, "Failed to fetch a task; will retry.");
                    }
                }

                if (shouldStop)
                {
                    return;
                }

                // Soft failure; wait a bit before next signal consumption
                try
                {
                    await Task.Delay(500, stoppingToken);
                }
                catch
                {
                    break;
                }
            }
        }
    }

    private async Task<bool> CheckIdleShutdownAsync(
        ILogger<RemoteTaskProcessor> logger,
        CancellationToken stoppingToken
    )
    {
        if (idleShutdown is null || _toStream is null)
        {
            return false;
        }

        if (
            StreamingTaskId is not null
            || PrefetchedTaskId is not null
            || _toStream.Reader.Count > 0
        )
        {
            idleShutdown.ResetIdle();
            return false;
        }

        if (!idleShutdown.ShouldShutdownOnIdle())
        {
            return false;
        }

        if (await idleShutdown.TryTriggerAsync(stoppingToken))
        {
            logger.LogInformation("Requesting application shutdown after idle callback.");
            appLifetime?.StopApplication();
        }

        return true;
    }

    private async Task StreamingLoop(CancellationToken stoppingToken)
    {
        if (_toStream is null)
        {
            return;
        }

        using var scope = serviceScopeFactory.CreateScope();
        var client =
            scope.ServiceProvider.GetRequiredService<UpscalingService.UpscalingServiceClient>();
        var controlClient = scope.ServiceProvider.GetService<ControlGrpcClient>()?.Client ?? client;
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<RemoteTaskProcessor>>();
        var pageStreamClient = scope.ServiceProvider.GetRequiredService<PageStreamClient>();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (runtimeSettings?.IsPauseRequested == true)
                {
                    await DrainPrefetchedTasksAsync(controlClient, logger, "Paused by server");
                }

                StreamingItem item;
                try
                {
                    item = await _toStream.Reader.ReadAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (PrefetchedTaskId == item.TaskId)
                {
                    PrefetchedTaskId = null;
                }

                StreamingTaskId = item.TaskId;

                // Close the handoff race where FetchLoop claimed an item just before the server
                // signaled pause: release it immediately instead of starting a new chapter.
                if (runtimeSettings?.IsPauseRequested == true)
                {
                    await ReleaseStreamingItemAsync(
                        controlClient,
                        item,
                        logger,
                        "Paused by server"
                    );
                    StreamingTaskId = null;
                    await DrainPrefetchedTasksAsync(controlClient, logger, "Paused by server");
                    _fetchSignals?.Writer.TryWrite(true);
                    continue;
                }

                if (item.PersistentKeepAliveCts.IsCancellationRequested)
                {
                    logger.LogInformation(
                        "Task {TaskId} was cancelled prior to page streaming, skipping.",
                        item.TaskId
                    );
                    // Clean stop, not a failure: drop any count the task accumulated earlier, or the
                    // stale entry outlives the task for the process lifetime.
                    _softFailures.Reset(item.TaskId);
                    await item.PersistentKeepAliveCts.CancelAsync();
                    try
                    {
                        await item.PersistentKeepAliveTask;
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(
                            ex,
                            "The keep-alive task for {TaskId} faulted.",
                            item.TaskId
                        );
                    }
                    item.PersistentKeepAliveCts.Dispose();
                    StreamingTaskId = null;
                    // Re-signal the fetch loop, or it would block on _fetchSignals forever and the
                    // worker would stop claiming tasks.
                    _fetchSignals?.Writer.TryWrite(true);
                    continue;
                }

                using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(
                    stoppingToken,
                    item.PersistentKeepAliveCts.Token
                );
                using var drainCts = new CancellationTokenSource();
                item.KeepAliveState.AttachDrainCts(drainCts);

                try
                {
                    if (item.TaskType == TaskType.SplitDetection)
                    {
                        logger.LogInformation(
                            "Page-streaming split detection for task {TaskId}.",
                            item.TaskId
                        );
                        await pageStreamClient.RunDetectionAsync(
                            client,
                            item.TaskId,
                            streamCts.Token,
                            drainCts.Token
                        );
                    }
                    else
                    {
                        logger.LogInformation("Page-streaming task {TaskId}.", item.TaskId);
                        await pageStreamClient.RunAsync(
                            client,
                            item.TaskId,
                            item.Profile,
                            streamCts.Token,
                            drainCts.Token
                        );
                    }

                    // Completed without a soft failure; clear this task's counter.
                    _softFailures.Reset(item.TaskId);
                }
                catch (PageStreamPausedException)
                {
                    // Cooperative pause between pages: in-flight page already uploaded and committed.
                    // Release the task back to the queue instead of reporting a failure.
                    _softFailures.Reset(item.TaskId);
                    string workerId = workerConfig?.Value.ResolveWorkerId()
                        ?? Environment.MachineName;
                    logger.LogInformation(
                        "Task {TaskId} paused cooperatively between pages; releasing back to server.",
                        item.TaskId
                    );
                    try
                    {
                        await controlClient.ReleaseTaskAsync(
                            new ReleaseTaskRequest
                            {
                                TaskId = item.TaskId,
                                Reason = "Paused by server",
                                WorkerId = workerId,
                            },
                            deadline: DateTime.UtcNow.AddSeconds(15),
                            cancellationToken: stoppingToken
                        );
                    }
                    catch (Exception releaseEx)
                    {
                        logger.LogWarning(
                            releaseEx,
                            "Failed to release paused task {TaskId}; letting the server requeue it.",
                            item.TaskId
                        );
                    }

                    await DrainPrefetchedTasksAsync(controlClient, logger, "Paused by server");
                }
                catch (OperationCanceledException)
                {
                    // Normal user interruption or task cancellation. A clean stop is not a failure, so
                    // clear the task's counter like the success and terminal paths do; otherwise a task
                    // that was counted and then cancelled keeps its stale count for the process.
                    _softFailures.Reset(item.TaskId);
                }
                catch (RpcException ex)
                    when (stoppingToken.IsCancellationRequested
                        && ex.StatusCode == StatusCode.Cancelled
                    )
                {
                    _softFailures.Reset(item.TaskId);
                    logger.LogDebug(
                        "Streaming task {TaskId} cancelled because the worker is shutting down.",
                        item.TaskId
                    );
                }
                catch (Exception) when (item.KeepAliveState.TaskGone)
                {
                    // The server no longer tracks the task: its keep-alive answered NotFound, which
                    // cancelled this stream. grpc-dotnet reports that cancellation as
                    // RpcException(StatusCode.Cancelled), not as an OperationCanceledException, so it
                    // otherwise fell into the general catch and consumed a soft-failure slot for a task
                    // the server already retired — repeated infrastructure requeues could then push it to
                    // the terminal cap. A task the server has forgotten needs no report: stop cleanly,
                    // dropping whatever count it accumulated before it was retired.
                    _softFailures.Reset(item.TaskId);
                    logger.LogInformation(
                        "Task {TaskId} stopped streaming because the server no longer tracks it.",
                        item.TaskId
                    );
                }
                catch (Exception ex)
                {
                    int softFailures = _softFailures.Increment(item.TaskId);

                    bool reported = await HandleStreamingFailureAsync(
                        controlClient,
                        item.TaskId,
                        ex,
                        logger,
                        stoppingToken,
                        softFailures
                    );
                    if (reported)
                    {
                        // The task is terminal, so its counter will never be read again; drop it rather
                        // than letting the map grow one entry per permanently-failed task.
                        _softFailures.Reset(item.TaskId);
                    }
                }
                finally
                {
                    item.KeepAliveState.DetachDrainCts();
                    await item.PersistentKeepAliveCts.CancelAsync();
                    try
                    {
                        await item.PersistentKeepAliveTask;
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(
                            ex,
                            "The keep-alive task for {TaskId} faulted.",
                            item.TaskId
                        );
                    }
                    item.PersistentKeepAliveCts.Dispose();
                    StreamingTaskId = null;
                    _fetchSignals?.Writer.TryWrite(true);
                }
            }
        }
        finally
        {
            await DrainPrefetchedTasksAsync(controlClient, logger, "Worker stopping");
        }
    }

    private async Task DrainPrefetchedTasksAsync(
        UpscalingService.UpscalingServiceClient controlClient,
        ILogger logger,
        string reason
    )
    {
        if (_toStream is null)
        {
            return;
        }

        while (_toStream.Reader.TryRead(out StreamingItem? pending))
        {
            await ReleaseStreamingItemAsync(controlClient, pending, logger, reason);
        }
    }

    private async Task ReleaseStreamingItemAsync(
        UpscalingService.UpscalingServiceClient controlClient,
        StreamingItem pending,
        ILogger logger,
        string reason
    )
    {
        if (PrefetchedTaskId == pending.TaskId)
        {
            PrefetchedTaskId = null;
        }

        string workerId = workerConfig?.Value.ResolveWorkerId() ?? Environment.MachineName;
        try
        {
            await controlClient.ReleaseTaskAsync(
                new ReleaseTaskRequest
                {
                    TaskId = pending.TaskId,
                    Reason = reason,
                    WorkerId = workerId,
                },
                deadline: DateTime.UtcNow.AddSeconds(15),
                cancellationToken: CancellationToken.None
            );
        }
        catch (Exception releaseEx)
        {
            logger.LogWarning(
                releaseEx,
                "Failed to release prefetched task {TaskId} ({Reason}); letting the server requeue it.",
                pending.TaskId,
                reason
            );
        }
        finally
        {
            await pending.PersistentKeepAliveCts.CancelAsync();
            try
            {
                await pending.PersistentKeepAliveTask;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "The keep-alive task for {TaskId} faulted.", pending.TaskId);
            }
            pending.PersistentKeepAliveCts.Dispose();
        }
    }

    internal static UpscalerProfile GetProfileFromResponse(
        Api.Upscaling.UpscalerProfile? upscalerProfile
    )
    {
        if (upscalerProfile == null)
        {
            return new UpscalerProfile
            {
                Name = "None",
                CompressionFormat = CompressionFormat.Webp,
                Quality = 75,
                ScalingFactor = ScaleFactor.OneX,
                UpscalerMethod = UpscalerMethod.MangaJaNai,
            };
        }

        return new UpscalerProfile
        {
            CompressionFormat = upscalerProfile.CompressionFormat switch
            {
                Api.Upscaling.CompressionFormat.Webp => CompressionFormat.Webp,
                Api.Upscaling.CompressionFormat.Png => CompressionFormat.Png,
                Api.Upscaling.CompressionFormat.Jpg => CompressionFormat.Jpg,
                Api.Upscaling.CompressionFormat.Avif => CompressionFormat.Avif,
                _ => throw new InvalidOperationException("Unknown compression format."),
            },
            Name = upscalerProfile.Name,
            Quality = upscalerProfile.Quality,
            ScalingFactor = upscalerProfile.ScalingFactor switch
            {
                Api.Upscaling.ScaleFactor.OneX => ScaleFactor.OneX,
                Api.Upscaling.ScaleFactor.TwoX => ScaleFactor.TwoX,
                Api.Upscaling.ScaleFactor.ThreeX => ScaleFactor.ThreeX,
                Api.Upscaling.ScaleFactor.FourX => ScaleFactor.FourX,
                _ => throw new InvalidOperationException("Unknown scaling factor."),
            },
            UpscalerMethod = upscalerProfile.UpscalerMethod switch
            {
                Api.Upscaling.UpscalerMethod.MangaJaNai => UpscalerMethod.MangaJaNai,
                _ => throw new InvalidOperationException("Unknown upscaler method."),
            },
        };
    }

    private sealed record StreamingItem(
        int TaskId,
        TaskType TaskType,
        UpscalerProfile Profile,
        CancellationTokenSource PersistentKeepAliveCts,
        Task PersistentKeepAliveTask,
        KeepAliveState KeepAliveState
    );

    /// <summary>
    /// Set by the keep-alive pump when the server reports the in-flight task is gone (a NotFound
    /// keep-alive). The streaming loop reads it to treat the resulting stream cancellation as a clean
    /// stop rather than a soft failure.
    /// </summary>
    private sealed class KeepAliveState
    {
        private int _taskGone;
        private CancellationTokenSource? _drainCts;
        private int _pauseRequested;

        public bool TaskGone => Volatile.Read(ref _taskGone) != 0;

        public void MarkTaskGone() => Interlocked.Exchange(ref _taskGone, 1);

        public void AttachDrainCts(CancellationTokenSource drainCts)
        {
            Volatile.Write(ref _drainCts, drainCts);
            if (Volatile.Read(ref _pauseRequested) != 0)
            {
                TryCancelDrain(drainCts);
            }
        }

        public void DetachDrainCts() => Volatile.Write(ref _drainCts, null);

        public void CancelDrain()
        {
            Interlocked.Exchange(ref _pauseRequested, 1);
            TryCancelDrain(Volatile.Read(ref _drainCts));
        }

        private static void TryCancelDrain(CancellationTokenSource? cts)
        {
            if (cts is null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException) { }
        }
    }
}
