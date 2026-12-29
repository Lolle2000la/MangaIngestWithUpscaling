using System.Reflection;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.RemoteWorker.Background;
using MangaIngestWithUpscaling.RemoteWorker.Configuration;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.RemoteWorker.Tests.Background;

/// <summary>
/// Drives the full <see cref="RemoteTaskProcessor.ExecuteAsync"/> claim → stream loop against a
/// stubbed server, so the consecutive-soft-failure counter and its cap are exercised end to end (not
/// just the extracted classifier). The streaming client's manifest call is the failure point, which
/// keeps the test independent of the upscaler and the page protocol.
/// </summary>
public class RemoteTaskProcessorLoopTests
{
    /// <summary>Mirrors <c>SoftFailureTracker.MaxConsecutiveSoftFailures</c>.</summary>
    private const int SoftFailureCap = SoftFailureTracker.MaxConsecutiveSoftFailures;

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_ReportsATransientFailureOnlyAfterTheSoftFailureCap()
    {
        // A transient failure that keeps recurring is deterministic in practice. The loop must count
        // consecutive soft failures and report only after the cap, so a one-off blip keeps the spool
        // (no report) while a deterministically-bad task still surfaces instead of cycling forever.
        int manifestCalls = 0;
        var reported = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var client = CreateServer(
            manifestError: () =>
            {
                Interlocked.Increment(ref manifestCalls);
                return new RpcException(new Status(StatusCode.Unavailable, "blip"));
            },
            onReported: () => reported.TrySetResult(Volatile.Read(ref manifestCalls))
        );

        RemoteTaskProcessor processor = CreateProcessor(client);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await processor.StartAsync(cts.Token);
        try
        {
            int callsAtReport = await reported.Task.WaitAsync(
                TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken
            );

            Assert.Equal(SoftFailureCap, callsAtReport);
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_ResetsTheSoftFailureCounterAfterACleanStop()
    {
        // A task that fails transiently and is then cleanly cancelled must not carry its old count
        // into the next delegation: the clean-stop branch resets it, exactly as the success and
        // terminal paths do. Without the reset the pre-cancellation failure still counts, so the
        // cap is reached one manifest call earlier (6 instead of the reset's 7).
        int manifestCalls = 0;
        var reported = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var client = CreateServer(
            manifestError: () =>
            {
                int call = Interlocked.Increment(ref manifestCalls);
                return call == 2
                    ? new OperationCanceledException("clean stop")
                    : new RpcException(new Status(StatusCode.Unavailable, "blip"));
            },
            onReported: () => reported.TrySetResult(Volatile.Read(ref manifestCalls))
        );

        RemoteTaskProcessor processor = CreateProcessor(client);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await processor.StartAsync(cts.Token);
        try
        {
            int callsAtReport = await reported.Task.WaitAsync(
                TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken
            );

            // The clean stop is the second manifest call; the five counted failures that reach the
            // cap span calls 1 and 3-7. A reset-less branch would report at call 6.
            Assert.Equal(SoftFailureCap + 2, callsAtReport);
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_ReportsAPermanentFailureImmediately()
    {
        // A deterministic failure must not be retried to the cap: report it on the first attempt so a
        // bad task is surfaced promptly rather than requeued five times.
        int manifestCalls = 0;
        var reported = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var client = CreateServer(
            manifestError: () =>
            {
                Interlocked.Increment(ref manifestCalls);
                return new RpcException(new Status(StatusCode.InvalidArgument, "bad"));
            },
            onReported: () => reported.TrySetResult(Volatile.Read(ref manifestCalls))
        );

        RemoteTaskProcessor processor = CreateProcessor(client);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await processor.StartAsync(cts.Token);
        try
        {
            int callsAtReport = await reported.Task.WaitAsync(
                TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken
            );

            Assert.Equal(1, callsAtReport);
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
        }
    }

    private static RemoteTaskProcessor CreateProcessor(
        UpscalingService.UpscalingServiceClient client,
        ITaskClaimSource? claimSource = null,
        ILogger<RemoteTaskProcessor>? logger = null,
        IdleShutdownCoordinator? idleShutdown = null,
        IHostApplicationLifetime? appLifetime = null
    )
    {
        var provider = new ServiceCollection()
            .AddSingleton(client)
            .AddSingleton<ITaskClaimSource>(claimSource ?? new FakeTaskClaimSource())
            .AddSingleton(CreatePageStreamClient())
            .AddSingleton(logger ?? Substitute.For<ILogger<RemoteTaskProcessor>>())
            // The fetch loop now consults the quiet-hours gate, so the real registration is used here:
            // a disabled config must leave the loop claiming exactly as before.
            .AddSingleton(Options.Create(new QuietHoursConfig()))
            .AddSingleton<IQuietHoursGate, QuietHoursGate>()
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
        return new RemoteTaskProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            idleShutdown: idleShutdown,
            appLifetime: appLifetime
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_StreamingLoopCancelledOnShutdown_SuppressesErrorAndWarningLogs()
    {
        var enteredManifest = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var logger = new RecordingLogger<RemoteTaskProcessor>();
        var client = Substitute.For<UpscalingService.UpscalingServiceClient>();
        client
            .GetPageManifestAsync(
                Arg.Any<PageManifestRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                CancellationToken ct = callInfo.ArgAt<CancellationToken>(3);
                enteredManifest.TrySetResult();
                return new AsyncUnaryCall<PageManifestResponse>(
                    WaitForCancelAndThrowRpcCancelled(ct),
                    Task.FromResult(new Metadata()),
                    () => new Status(StatusCode.Cancelled, "Client cancelled"),
                    () => new Metadata(),
                    () => { }
                );
            });
        client
            .KeepAliveAsync(
                Arg.Any<KeepAliveRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => Unary(new KeepAliveResponse { IsAlive = true }));
        client
            .ReleaseTaskAsync(
                Arg.Any<ReleaseTaskRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => Unary(new Empty()));

        var claimSource = new OneShotTaskClaimSource();
        RemoteTaskProcessor processor = CreateProcessor(client, claimSource, logger);
        await processor.StartAsync(TestContext.Current.CancellationToken);

        await enteredManifest.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken
        );
        await processor.StopAsync(CancellationToken.None);

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(1, claimSource.DisconnectCalls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_WhenIdleShutdownTriggered_SendsIdleShutdownReason()
    {
        var shutdownRequested = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var idleCoordinator = new IdleShutdownCoordinator(
            Options.Create(new WorkerConfig { IdleShutdownSeconds = 1 }),
            Substitute.For<IIdleCallbackRunner>(),
            Substitute.For<ILogger<IdleShutdownCoordinator>>(),
            new ImmediatelyIdleTimeProvider()
        );
        var appLifetime = Substitute.For<IHostApplicationLifetime>();
        appLifetime.When(l => l.StopApplication()).Do(_ => shutdownRequested.TrySetResult());

        var claimSource = new EmptyDisconnectClaimSource();
        var logger = new RecordingLogger<RemoteTaskProcessor>();
        UpscalingService.UpscalingServiceClient client = CreateServer(
            manifestError: () => new RpcException(new Status(StatusCode.Internal, "unused")),
            onReported: () => { }
        );

        RemoteTaskProcessor processor = CreateProcessor(
            client,
            claimSource,
            logger,
            idleCoordinator,
            appLifetime
        );
        await processor.StartAsync(TestContext.Current.CancellationToken);

        await shutdownRequested.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken
        );
        await processor.StopAsync(CancellationToken.None);

        Assert.Equal(1, claimSource.DisconnectCalls);
        Assert.Equal("idle_shutdown", claimSource.LastDisconnectReason);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information
            && e.Message.Contains(
                "Notified server of worker disconnect (idle_shutdown).",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_OnShutdown_CallsDisconnectAndSuppressesCancelledErrorLogs()
    {
        var enteredClaim = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var claimSource = new CancellingDisconnectClaimSource(enteredClaim);
        var logger = new RecordingLogger<RemoteTaskProcessor>();
        UpscalingService.UpscalingServiceClient client = CreateServer(
            manifestError: () => new RpcException(new Status(StatusCode.Internal, "unused")),
            onReported: () => { }
        );

        RemoteTaskProcessor processor = CreateProcessor(client, claimSource, logger);
        await processor.StartAsync(TestContext.Current.CancellationToken);

        await enteredClaim.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken
        );
        await processor.StopAsync(CancellationToken.None);

        Assert.Equal(1, claimSource.DisconnectCalls);
        Assert.Equal("shutdown", claimSource.LastDisconnectReason);
        Assert.False(claimSource.DisconnectTokenWasCancelled);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Error);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information
            && e.Message.Contains(
                "Notified server of worker disconnect (shutdown).",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_DoesNotSpinWhenTheServerKeepsOfferingTheInFlightTask()
    {
        // The claim loop retries the task it is already streaming on an inner `continue`, so it must
        // not poll the claim RPC at a short fixed cadence. Forcing the in-flight id by hand makes
        // that branch the very first claim, and the claim count over a short window pins the
        // backoff: the 5 s dispatcher tick leaves a single claim, whereas the previous 200 ms retry
        // produced several per second for as long as the server re-offered the task.
        int claims = 0;
        var claimSource = new CountingTaskClaimSource(() => Interlocked.Increment(ref claims));
        UpscalingService.UpscalingServiceClient client = CreateServer(
            manifestError: () => new RpcException(new Status(StatusCode.Internal, "unused")),
            onReported: () => { }
        );

        RemoteTaskProcessor processor = CreateProcessor(client, claimSource);
        ForceStreamingTaskId(processor, 1);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await processor.StartAsync(cts.Token);
        try
        {
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            Assert.InRange(Volatile.Read(ref claims), 1, 2);
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
        }
    }

    private static void ForceStreamingTaskId(RemoteTaskProcessor processor, int taskId) =>
        typeof(RemoteTaskProcessor)
            .GetField("_streamingTaskIdValue", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(processor, taskId);

    private static async Task<PageManifestResponse> WaitForCancelAndThrowRpcCancelled(
        CancellationToken ct
    )
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        catch (OperationCanceledException)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "Client cancelled"));
        }

        return new PageManifestResponse();
    }

    private sealed class OneShotTaskClaimSource : ITaskClaimSource
    {
        private int _claimed;
        public int DisconnectCalls { get; private set; }

        public async Task<UpscaleTaskDelegationResponse> RequestTaskWithHintAsync(
            CancellationToken stoppingToken
        )
        {
            if (Interlocked.Exchange(ref _claimed, 1) == 0)
            {
                return new UpscaleTaskDelegationResponse
                {
                    TaskId = 99,
                    TaskType = TaskType.Upscale,
                };
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            return new UpscaleTaskDelegationResponse { TaskId = -1 };
        }

        public Task<bool> DisconnectAsync(string reason, CancellationToken cancellationToken)
        {
            DisconnectCalls++;
            return Task.FromResult(true);
        }
    }

    private sealed class EmptyDisconnectClaimSource : ITaskClaimSource
    {
        public int DisconnectCalls { get; private set; }
        public string? LastDisconnectReason { get; private set; }

        public Task<UpscaleTaskDelegationResponse> RequestTaskWithHintAsync(
            CancellationToken stoppingToken
        ) => Task.FromResult(new UpscaleTaskDelegationResponse { TaskId = -1 });

        public Task<bool> DisconnectAsync(string reason, CancellationToken cancellationToken)
        {
            DisconnectCalls++;
            LastDisconnectReason = reason;
            return Task.FromResult(true);
        }
    }

    private sealed class ImmediatelyIdleTimeProvider : TimeProvider
    {
        private long _calls;

        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(
                Interlocked.Increment(ref _calls) * 10
            );
    }

    private sealed class CancellingDisconnectClaimSource(TaskCompletionSource enteredClaim)
        : ITaskClaimSource
    {
        public int DisconnectCalls { get; private set; }
        public string? LastDisconnectReason { get; private set; }
        public bool DisconnectTokenWasCancelled { get; private set; }

        public async Task<UpscaleTaskDelegationResponse> RequestTaskWithHintAsync(
            CancellationToken stoppingToken
        )
        {
            enteredClaim.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                throw new RpcException(new Status(StatusCode.Cancelled, "Client cancelled"));
            }

            return new UpscaleTaskDelegationResponse { TaskId = -1 };
        }

        public Task<bool> DisconnectAsync(string reason, CancellationToken cancellationToken)
        {
            DisconnectCalls++;
            LastDisconnectReason = reason;
            DisconnectTokenWasCancelled = cancellationToken.IsCancellationRequested;
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_entries)
                {
                    return _entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            lock (_entries)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    /// <summary>Counts claim attempts; always returns the same task so the in-flight branch repeats.</summary>
    private sealed class CountingTaskClaimSource(Action onClaim) : ITaskClaimSource
    {
        public Task<UpscaleTaskDelegationResponse> RequestTaskWithHintAsync(
            CancellationToken stoppingToken
        )
        {
            onClaim();
            return Task.FromResult(
                new UpscaleTaskDelegationResponse { TaskId = 1, TaskType = TaskType.Upscale }
            );
        }
    }

    /// <summary>
    /// Drives the claim seam without gRPC: every claim returns the same task, so the loop keeps
    /// failing it and the soft-failure counter is exercised.
    /// </summary>
    private sealed class FakeTaskClaimSource : ITaskClaimSource
    {
        public Task<UpscaleTaskDelegationResponse> RequestTaskWithHintAsync(
            CancellationToken stoppingToken
        ) =>
            Task.FromResult(
                new UpscaleTaskDelegationResponse { TaskId = 1, TaskType = TaskType.Upscale }
            );
    }

    private static PageStreamClient CreatePageStreamClient()
    {
        var provider = new ServiceCollection()
            .AddSingleton(Substitute.For<IImageResizeService>())
            .BuildServiceProvider();
        return new PageStreamClient(
            Substitute.For<IMangaJaNaiWorkerClient>(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new UpscalerConfig { ImageFormatConversionRules = [] }),
            new StubEngineIdentityProvider(),
            Substitute.For<ILogger<PageStreamClient>>()
        );
    }

    private static UpscalingService.UpscalingServiceClient CreateServer(
        Func<Exception> manifestError,
        Action onReported
    )
    {
        var client = Substitute.For<UpscalingService.UpscalingServiceClient>();
        client
            .GetPageManifestAsync(
                Arg.Any<PageManifestRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => throw manifestError());
        client
            .ReportTaskFailedAsync(
                Arg.Any<ReportTaskFailedRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                onReported();
                return Unary(new Empty());
            });
        client
            .KeepAliveAsync(
                Arg.Any<KeepAliveRequest>(),
                Arg.Any<Metadata>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => Unary(new KeepAliveResponse { IsAlive = true }));
        return client;
    }

    private static AsyncUnaryCall<T> Unary<T>(T value) =>
        new(
            Task.FromResult(value),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => { }
        );

    private sealed class StubEngineIdentityProvider : IEngineIdentityProvider
    {
        public string Upscaler => "test-engine";
        public string Detector => "test-engine";
    }
}
