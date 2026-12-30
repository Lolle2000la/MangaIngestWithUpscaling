using System.Net;
using System.Reflection;
using System.Text;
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

public class IdleShutdownTests
{
    [Fact]
    public async Task Coordinator_TriggersOnceAfterIdleTimeout()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var runner = Substitute.For<IIdleCallbackRunner>();
        var config = Options.Create(new WorkerConfig { IdleShutdownSeconds = 60 });
        var coordinator = new IdleShutdownCoordinator(
            config,
            runner,
            Substitute.For<ILogger<IdleShutdownCoordinator>>(),
            clock
        );

        Assert.False(coordinator.ShouldShutdownOnIdle());
        Assert.Equal(clock.GetUtcNow(), coordinator.IdleSinceUtc);

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(coordinator.ShouldShutdownOnIdle());

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(coordinator.ShouldShutdownOnIdle());

        Assert.True(await coordinator.TryTriggerAsync(TestContext.Current.CancellationToken));
        Assert.False(await coordinator.TryTriggerAsync(TestContext.Current.CancellationToken));
        Assert.False(coordinator.ShouldShutdownOnIdle());
        await runner.Received(1).RunAsync(config.Value, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Coordinator_RequireTaskBeforeIdleShutdown_GatesTimer()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var coordinator = new IdleShutdownCoordinator(
            Options.Create(
                new WorkerConfig { IdleShutdownSeconds = 10, RequireTaskBeforeIdleShutdown = true }
            ),
            Substitute.For<IIdleCallbackRunner>(),
            Substitute.For<ILogger<IdleShutdownCoordinator>>(),
            clock
        );

        Assert.False(coordinator.ShouldShutdownOnIdle());
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(coordinator.ShouldShutdownOnIdle());
        Assert.Null(coordinator.IdleSinceUtc);

        coordinator.RecordTaskClaimed();
        Assert.True(coordinator.HasProcessedAnyTask);
        Assert.False(coordinator.ShouldShutdownOnIdle());

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(coordinator.ShouldShutdownOnIdle());
    }

    [Fact]
    public void Coordinator_ResetIdle_ClearsTimer()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var coordinator = new IdleShutdownCoordinator(
            Options.Create(new WorkerConfig { IdleShutdownSeconds = 30 }),
            Substitute.For<IIdleCallbackRunner>(),
            Substitute.For<ILogger<IdleShutdownCoordinator>>(),
            clock
        );

        Assert.False(coordinator.ShouldShutdownOnIdle());
        clock.Advance(TimeSpan.FromSeconds(25));
        coordinator.ResetIdle();
        Assert.Null(coordinator.IdleSinceUtc);

        Assert.False(coordinator.ShouldShutdownOnIdle());
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.False(coordinator.ShouldShutdownOnIdle());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(coordinator.ShouldShutdownOnIdle());
    }

    [Fact]
    public async Task Runner_ExpandsEnvVars_SendsMethodHeadersBody_AndRetries()
    {
        string varName = $"MIWU_TEST_IDLE_{Guid.NewGuid():N}";
        string tokenVar = $"MIWU_TEST_TOKEN_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(varName, "42");
        Environment.SetEnvironmentVariable(tokenVar, "secret-token");
        try
        {
            var captured = new List<(HttpMethod Method, string Url, string? Auth, string? Body)>();
            int attempt = 0;
            var handler = new StubHttpMessageHandler(
                async (req, ct) =>
                {
                    string? body = req.Content is null
                        ? null
                        : await req.Content.ReadAsStringAsync(ct);
                    captured.Add(
                        (
                            req.Method,
                            req.RequestUri!.ToString(),
                            req.Headers.Authorization?.ToString(),
                            body
                        )
                    );
                    attempt++;
                    return attempt == 1
                        ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        : new HttpResponseMessage(HttpStatusCode.OK);
                }
            );

            var runner = new IdleCallbackRunner(
                Substitute.For<ILogger<IdleCallbackRunner>>(),
                httpMessageHandler: handler
            );
            var config = new WorkerConfig
            {
                IdleCallbackUrl = $"https://example.test/instances/${varName}/",
                IdleCallbackMethod = "DELETE",
                IdleCallbackHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = $"Bearer ${{{tokenVar}}}",
                },
                IdleCallbackBody = $"{{\"id\":\"${varName}\",\"literal\":\"$DOES_NOT_EXIST\"}}",
                IdleCallbackRetries = 3,
                IdleCallbackTimeoutSeconds = 5,
            };

            await runner.RunAsync(config, TestContext.Current.CancellationToken);

            Assert.Equal(2, captured.Count);
            Assert.Equal(HttpMethod.Delete, captured[0].Method);
            Assert.Equal("https://example.test/instances/42/", captured[0].Url);
            Assert.Equal("Bearer secret-token", captured[0].Auth);
            Assert.Equal("{\"id\":\"42\",\"literal\":\"$DOES_NOT_EXIST\"}", captured[0].Body);
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, null);
            Environment.SetEnvironmentVariable(tokenVar, null);
        }
    }

    [Fact]
    public async Task Runner_ExecutesShellCommand()
    {
        var runner = new IdleCallbackRunner(Substitute.For<ILogger<IdleCallbackRunner>>());
        var config = new WorkerConfig
        {
            IdleCallbackCommand = "echo ok",
            IdleCallbackRetries = 1,
            IdleCallbackTimeoutSeconds = 5,
        };

        await runner.RunAsync(config, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Processor_Unavailable_WhenPauseOptInEnabled_DoesNotTriggerIdleShutdown()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var runner = Substitute.For<IIdleCallbackRunner>();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        var config = Options.Create(
            new WorkerConfig { IdleShutdownSeconds = 1, PauseIdleTimerOnUnavailable = true }
        );
        var coordinator = new IdleShutdownCoordinator(
            config,
            runner,
            Substitute.For<ILogger<IdleShutdownCoordinator>>(),
            clock
        );

        var unavailableClaim = new FuncTaskClaimSource(_ =>
            throw new RpcException(new Status(StatusCode.Unavailable, "server restarting"))
        );

        RemoteTaskProcessor processor = CreateProcessor(
            unavailableClaim,
            coordinator,
            lifetime,
            config
        );

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await processor.StartAsync(cts.Token);
        try
        {
            await Task.Delay(300, TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(300, TestContext.Current.CancellationToken);

            Assert.Null(coordinator.IdleSinceUtc);
            lifetime.DidNotReceive().StopApplication();
            await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, CancellationToken.None);
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Processor_Unavailable_ByDefault_TriggersIdleShutdown()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var triggered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var runner = Substitute.For<IIdleCallbackRunner>();
        runner
            .RunAsync(Arg.Any<WorkerConfig>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                triggered.TrySetResult();
                return Task.CompletedTask;
            });
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        var config = Options.Create(new WorkerConfig { IdleShutdownSeconds = 10 });
        var coordinator = new IdleShutdownCoordinator(
            config,
            runner,
            Substitute.For<ILogger<IdleShutdownCoordinator>>(),
            clock
        );

        var unavailableClaim = new FuncTaskClaimSource(_ =>
            throw new RpcException(new Status(StatusCode.Unavailable, "server restarting"))
        );

        RemoteTaskProcessor processor = CreateProcessor(
            unavailableClaim,
            coordinator,
            lifetime,
            config
        );

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await processor.StartAsync(cts.Token);
        try
        {
            for (int i = 0; i < 40 && coordinator.IdleSinceUtc is null; i++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.NotNull(coordinator.IdleSinceUtc);
            clock.Advance(TimeSpan.FromSeconds(11));

            await triggered.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken
            );
            lifetime.Received(1).StopApplication();
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Processor_TrueIdle_TriggersCallbackAndStopsApplication()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var triggered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var runner = Substitute.For<IIdleCallbackRunner>();
        runner
            .RunAsync(Arg.Any<WorkerConfig>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                triggered.TrySetResult();
                return Task.CompletedTask;
            });
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        var config = Options.Create(new WorkerConfig { IdleShutdownSeconds = 10 });
        var coordinator = new IdleShutdownCoordinator(
            config,
            runner,
            Substitute.For<ILogger<IdleShutdownCoordinator>>(),
            clock
        );

        var emptyClaim = new FuncTaskClaimSource(_ =>
            Task.FromResult(new UpscaleTaskDelegationResponse { TaskId = -1 })
        );

        RemoteTaskProcessor processor = CreateProcessor(emptyClaim, coordinator, lifetime, config);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await processor.StartAsync(cts.Token);
        try
        {
            // Wait for the first idle check to arm the clock.
            for (int i = 0; i < 40 && coordinator.IdleSinceUtc is null; i++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.NotNull(coordinator.IdleSinceUtc);
            clock.Advance(TimeSpan.FromSeconds(11));

            await triggered.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken
            );
            lifetime.Received(1).StopApplication();
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
        }
    }

    private static RemoteTaskProcessor CreateProcessor(
        ITaskClaimSource claimSource,
        IdleShutdownCoordinator coordinator,
        IHostApplicationLifetime lifetime,
        IOptions<WorkerConfig> config
    )
    {
        var client = Substitute.For<UpscalingService.UpscalingServiceClient>();
        var pageStreamProvider = new ServiceCollection()
            .AddSingleton(Substitute.For<IImageResizeService>())
            .BuildServiceProvider();
        var pageStreamClient = new PageStreamClient(
            Substitute.For<IMangaJaNaiWorkerClient>(),
            pageStreamProvider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new UpscalerConfig { ImageFormatConversionRules = [] }),
            new StubEngineIdentityProvider(),
            Substitute.For<ILogger<PageStreamClient>>()
        );

        var provider = new ServiceCollection()
            .AddSingleton(client)
            .AddSingleton(claimSource)
            .AddSingleton(pageStreamClient)
            .AddSingleton(Substitute.For<ILogger<RemoteTaskProcessor>>())
            .AddSingleton(Options.Create(new QuietHoursConfig()))
            .AddSingleton<IQuietHoursGate, QuietHoursGate>()
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();

        return new RemoteTaskProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            workerConfig: config,
            idleShutdown: coordinator,
            appLifetime: lifetime
        );
    }

    [Fact]
    public void FindUnsetEnvVars_DetectsMissingVarsWithoutExposingValues()
    {
        string setVar = $"MIWU_TEST_SET_{Guid.NewGuid():N}";
        string missingUrlVar = $"MIWU_TEST_MISSING_URL_{Guid.NewGuid():N}";
        string missingHeaderVar = $"MIWU_TEST_MISSING_HDR_{Guid.NewGuid():N}";
        string missingBodyVar = $"MIWU_TEST_MISSING_BODY_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(setVar, "super-secret-value");
        try
        {
            var config = new WorkerConfig
            {
                IdleCallbackUrl = $"https://example.test/${missingUrlVar}/${setVar}/",
                IdleCallbackHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = $"Bearer ${{{missingHeaderVar}}}",
                    ["X-Ok"] = $"${setVar}",
                },
                IdleCallbackBody = $"{{\"token\":\"${missingBodyVar}\"}}",
            };

            IReadOnlyList<(string Field, string VariableName)> unset =
                IdleCallbackRunner.FindUnsetEnvVars(config);

            Assert.Contains((nameof(WorkerConfig.IdleCallbackUrl), missingUrlVar), unset);
            Assert.Contains(
                ($"{nameof(WorkerConfig.IdleCallbackHeaders)}[Authorization]", missingHeaderVar),
                unset
            );
            Assert.Contains((nameof(WorkerConfig.IdleCallbackBody), missingBodyVar), unset);
            Assert.DoesNotContain(unset, entry => entry.VariableName == setVar);

            var logger = new CapturingLogger<IdleCallbackRunner>();
            IdleCallbackRunner.WarnUnsetEnvVars(config, logger);

            Assert.Equal(3, logger.Warnings.Count);
            Assert.All(logger.Warnings, msg => Assert.DoesNotContain("super-secret-value", msg));
            Assert.Contains(logger.Warnings, msg => msg.Contains(missingHeaderVar));
        }
        finally
        {
            Environment.SetEnvironmentVariable(setVar, null);
        }
    }

    [Fact]
    public async Task Runner_NonSuccessResponse_LogsTruncatedResponseBody()
    {
        string longBody = "{\"error\":\"not_found\",\"msg\":\"" + new string('x', 700) + "\"}";
        var handler = new StubHttpMessageHandler(
            (_, _) =>
                Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent(longBody, Encoding.UTF8, "application/json"),
                    }
                )
        );
        var logger = new CapturingLogger<IdleCallbackRunner>();

        var runner = new IdleCallbackRunner(logger, httpMessageHandler: handler);
        await runner.RunAsync(
            new WorkerConfig
            {
                IdleCallbackUrl = "https://example.test/instances/123/",
                IdleCallbackMethod = "DELETE",
                IdleCallbackRetries = 1,
            },
            TestContext.Current.CancellationToken
        );

        string warning = Assert.Single(logger.Warnings);
        Assert.Contains("404", warning);
        Assert.Contains("not_found", warning);
        Assert.Contains("...", warning);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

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
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class FuncTaskClaimSource(
        Func<CancellationToken, Task<UpscaleTaskDelegationResponse>> handler
    ) : ITaskClaimSource
    {
        public Task<UpscaleTaskDelegationResponse> RequestTaskWithHintAsync(
            CancellationToken stoppingToken
        ) => handler(stoppingToken);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => handler(request, cancellationToken);
    }

    private sealed class StubEngineIdentityProvider : IEngineIdentityProvider
    {
        public string Upscaler => "test-engine";
        public string Detector => "test-engine";
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
