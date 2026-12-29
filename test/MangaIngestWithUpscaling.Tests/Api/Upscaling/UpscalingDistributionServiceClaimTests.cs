using Grpc.Core;
using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Api.Upscaling;

/// <summary>
/// Regression tests for the claim RPC. A task is transitioned to Processing by
/// <see cref="DistributedUpscaleTaskProcessor.GetTaskForWorkerAsync" /> before the service can validate that it is
/// actually delegatable, so a validation failure must dispose of the claimed task instead of leaving
/// it for the dead-task reaper to requeue forever.
/// </summary>
public sealed class UpscalingDistributionServiceClaimTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly IServiceScope _serviceScope;
    private readonly ApplicationDbContext _serviceDbContext;
    private readonly TaskQueue _taskQueue;
    private readonly UnifiedTaskScheduler _scheduler;
    private readonly DistributedUpscaleTaskProcessor _processor;
    private readonly string _root;
    private readonly int _chapterId;

    public UpscalingDistributionServiceClaimTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));

        services.AddSingleton<IOptions<UpscalerConfig>>(
            Options.Create(new UpscalerConfig { RemoteOnly = true })
        );
        services.AddScoped(_ => Substitute.For<IRepairService>());
        services.AddScoped(_ => Substitute.For<IMetadataHandlingService>());

        _provider = services.BuildServiceProvider();
        using (var scope = _provider.CreateScope())
        {
            scope
                .ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .Database.EnsureCreated();
        }

        // A real chapter with a real source archive, so the processor's pre-handoff checks pass and
        // the task actually reaches the claim RPC's profile lookup.
        _root = Directory.CreateTempSubdirectory("distribution_claim").FullName;
        using (ApplicationDbContext ctx = _database.CreateContext())
        {
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = Path.Combine(_root, "orig"),
                UpscaledLibraryPath = Path.Combine(_root, "up"),
            };
            Directory.CreateDirectory(library.NotUpscaledLibraryPath);
            Directory.CreateDirectory(library.UpscaledLibraryPath!);
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                FileName = "ch1.cbz",
                RelativePath = "Series/Ch1.cbz",
                Manga = manga,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            ctx.Libraries.Add(library);
            ctx.SaveChanges();
            _chapterId = chapter.Id;

            string sourcePath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            File.WriteAllText(sourcePath, "source");
        }

        var scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();
        _scheduler = new UnifiedTaskScheduler(
            scopeFactory,
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0, () => 0),
            _provider.GetRequiredService<ILogger<UnifiedTaskScheduler>>()
        );
        _taskQueue = new TaskQueue(
            scopeFactory,
            _provider.GetRequiredService<ILogger<TaskQueue>>(),
            _scheduler
        );
        _processor = new DistributedUpscaleTaskProcessor(
            _taskQueue,
            scopeFactory,
            _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            _provider.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>(),
            new TaskPersistenceService(scopeFactory),
            _scheduler
        );

        _serviceScope = _provider.CreateScope();
        _serviceDbContext =
            _serviceScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    }

    public async ValueTask DisposeAsync()
    {
        _serviceScope.Dispose();
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequestUpscaleTask_WhenClaimedTaskProfileIsMissing_FailsTheTaskInsteadOfStrandingIt()
    {
        // A task whose upscaler profile no longer exists cannot be delegated, but it is claimed
        // (Processing, tracked as running) before the service notices. Returning "no task" without
        // failing it would leave it to the dead-task reaper, which requeues it without ever
        // consuming its retry budget, so the task would loop forever: never completed, never failed,
        // never surfaced. The service must fail the claimed task instead.
        var serviceCts = new CancellationTokenSource();
        await _taskQueue.EnqueueAsync(
            new UpscalePagesTask
            {
                ChapterId = _chapterId,
                UpscalerProfileId = 999_999,
                RetryFor = 0,
            }
        );
        int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;

        await _processor.StartAsync(serviceCts.Token);
        try
        {
            UpscalingDistributionService service = CreateService();

            UpscaleTaskDelegationResponse response = await service.RequestUpscaleTaskWithHint(
                new RequestTaskRequest { WorkerId = "test-worker" },
                Substitute.For<ServerCallContext>()
            );

            Assert.Equal(-1, response.TaskId);
            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.False(_processor.IsRunningRemotely(taskId));
        }
        finally
        {
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisconnectWorker_ReleasesLeasedTaskWithoutRetryPenalty_AndMarksWorkerOffline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var workerSettings = new WorkerSettingsService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<ILogger<WorkerSettingsService>>()
        );
        await workerSettings.EnsureLoadedAsync(ct);
        _scheduler.SetWorkerSettingsService(workerSettings);
        _scheduler.SetWorkerRemovedCallback(
            (id, eph) =>
                _ = workerSettings.HandleWorkerRemovedAsync(id, eph, CancellationToken.None)
        );

        const string workerId = "graceful-worker";
        await workerSettings.RecordWorkerHeartbeatAsync(
            workerId,
            displayName: "My GPU Box",
            isEphemeral: false,
            ct
        );
        DateTime? recordedLastSeen = workerSettings.TryGetWorkerSettings(workerId)?.LastSeenUtc;

        _scheduler.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = workerId,
                GroupId = $"remote:{workerId}",
                Kind = WorkerKind.Remote,
                DisplayName = "My GPU Box",
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.MlUpscale,
                },
                GroupCapacity = 1,
                MaxHeavyInGroup = 1,
                ReservedLightSlotsInGroup = 0,
                ObeysQuietHours = false,
                LeaseDuration = TimeSpan.FromMinutes(1),
            }
        );

        PersistedTask enqueued = await _scheduler.EnqueueAsync(
            new UpscalePagesTask { ChapterId = _chapterId, UpscalerProfileId = 1 },
            cancellationToken: ct
        );
        ClaimedTaskLease? lease = await _scheduler.WaitAndClaimForWorkerAsync(workerId, ct);
        Assert.NotNull(lease);
        Assert.Equal(enqueued.Id, lease.Task.Id);
        Assert.Contains(_scheduler.GetWorkersSnapshot(), w => w.WorkerId == workerId);

        PersistedTask? changedTask = null;
        _scheduler.TaskChanged += t =>
        {
            if (t.Id == enqueued.Id)
            {
                changedTask = t;
            }

            return Task.CompletedTask;
        };

        UpscalingDistributionService service = CreateService(workerSettings);
        DisconnectWorkerResponse response = await service.DisconnectWorker(
            new DisconnectWorkerRequest { WorkerId = workerId, Reason = "shutdown" },
            Substitute.For<ServerCallContext>()
        );

        Assert.True(response.Acknowledged);
        Assert.Equal(1, response.ReleasedTasks);

        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask task = await db
                .PersistedTasks.AsNoTracking()
                .SingleAsync(t => t.Id == enqueued.Id, ct);
            Assert.Equal(PersistedTaskStatus.Pending, task.Status);
            Assert.Null(task.AssignedWorkerId);
            Assert.Null(task.LeaseExpiresAtUtc);
            Assert.Equal(0, task.RetryCount);
        }

        Assert.NotNull(changedTask);
        Assert.Equal(PersistedTaskStatus.Pending, changedTask.Status);
        Assert.False(changedTask.IsRemote);
        Assert.Contains("shutdown", changedTask.WaitingReason);

        Assert.DoesNotContain(_scheduler.GetWorkersSnapshot(), w => w.WorkerId == workerId);
        WorkerStatusSnapshot offline = Assert.Single(
            _scheduler.GetAllWorkerStatusesIncludingOffline(),
            w => w.WorkerId == workerId
        );
        Assert.False(offline.IsOnline);
        Assert.Equal("My GPU Box", offline.DisplayName);
        Assert.Equal(recordedLastSeen, offline.LastSeenUtc);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisconnectWorker_WithEmptyWorkerId_ReturnsInvalidArgument()
    {
        UpscalingDistributionService service = CreateService();
        ServerCallContext context = Substitute.For<ServerCallContext>();

        DisconnectWorkerResponse response = await service.DisconnectWorker(
            new DisconnectWorkerRequest { WorkerId = "   " },
            context
        );

        Assert.False(response.Acknowledged);
        Assert.Equal(0, response.ReleasedTasks);
        Assert.Equal(StatusCode.InvalidArgument, context.Status.StatusCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisconnectWorker_WithLocalWorkerId_ReturnsInvalidArgumentAndLeavesWorkerOnline()
    {
        const string localWorkerId = "local-io-0";
        _scheduler.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = localWorkerId,
                GroupId = "local-io",
                Kind = WorkerKind.Local,
                DisplayName = "Local IO #1",
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.LocalIo,
                },
                GroupCapacity = 1,
                MaxHeavyInGroup = 1,
                ReservedLightSlotsInGroup = 0,
                ObeysQuietHours = false,
                LeaseDuration = TimeSpan.FromMinutes(1),
            }
        );

        UpscalingDistributionService service = CreateService();
        ServerCallContext context = Substitute.For<ServerCallContext>();

        DisconnectWorkerResponse response = await service.DisconnectWorker(
            new DisconnectWorkerRequest { WorkerId = localWorkerId, Reason = "shutdown" },
            context
        );

        Assert.False(response.Acknowledged);
        Assert.Equal(0, response.ReleasedTasks);
        Assert.Equal(StatusCode.InvalidArgument, context.Status.StatusCode);
        Assert.True(_scheduler.IsWorkerOnline(localWorkerId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisconnectWorker_ReleasesMultipleLeasedTasksAndSanitizesReason()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string workerId = "multi-slot-worker";
        _scheduler.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = workerId,
                GroupId = $"remote:{workerId}",
                Kind = WorkerKind.Remote,
                DisplayName = "Multi Slot",
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.MlUpscale,
                },
                GroupCapacity = 2,
                MaxHeavyInGroup = 2,
                ReservedLightSlotsInGroup = 0,
                ObeysQuietHours = false,
                LeaseDuration = TimeSpan.FromMinutes(1),
            }
        );

        PersistedTask task1 = await _scheduler.EnqueueAsync(
            new UpscalePagesTask { ChapterId = _chapterId, UpscalerProfileId = 1 },
            cancellationToken: ct
        );
        PersistedTask task2 = await _scheduler.EnqueueAsync(
            new UpscalePagesTask { ChapterId = _chapterId + 1, UpscalerProfileId = 1 },
            cancellationToken: ct
        );
        Assert.NotNull(await _scheduler.WaitAndClaimForWorkerAsync(workerId, ct));
        Assert.NotNull(await _scheduler.WaitAndClaimForWorkerAsync(workerId, ct));

        var waitingReasons = new Dictionary<int, string?>();
        _scheduler.TaskChanged += t =>
        {
            waitingReasons[t.Id] = t.WaitingReason;
            return Task.CompletedTask;
        };

        UpscalingDistributionService service = CreateService();
        DisconnectWorkerResponse response = await service.DisconnectWorker(
            new DisconnectWorkerRequest { WorkerId = workerId, Reason = new string('x', 128) },
            Substitute.For<ServerCallContext>()
        );

        Assert.True(response.Acknowledged);
        Assert.Equal(2, response.ReleasedTasks);
        Assert.False(_scheduler.IsWorkerOnline(workerId));

        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        List<PersistedTask> rows = await db
            .PersistedTasks.AsNoTracking()
            .Where(t => t.Id == task1.Id || t.Id == task2.Id)
            .ToListAsync(ct);
        Assert.All(rows, row =>
        {
            Assert.Equal(PersistedTaskStatus.Pending, row.Status);
            Assert.Null(row.AssignedWorkerId);
            Assert.Equal(0, row.RetryCount);
        });
        Assert.Equal("Worker disconnected (disconnect)", waitingReasons[task1.Id]);
        Assert.Equal("Worker disconnected (disconnect)", waitingReasons[task2.Id]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReleaseTaskForPauseAsync_WithStaleAttempt_DoesNotClobberReregisteredWorkersNewLease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string workerId = "reconnecting-worker";
        WorkerRegistration MakeReg() =>
            new()
            {
                WorkerId = workerId,
                GroupId = $"remote:{workerId}",
                Kind = WorkerKind.Remote,
                DisplayName = "Reconnecting",
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.MlUpscale,
                },
                GroupCapacity = 1,
                MaxHeavyInGroup = 1,
                ReservedLightSlotsInGroup = 0,
                ObeysQuietHours = false,
                LeaseDuration = TimeSpan.FromMinutes(1),
            };

        _scheduler.RegisterWorker(MakeReg());
        PersistedTask enqueued = await _scheduler.EnqueueAsync(
            new UpscalePagesTask { ChapterId = _chapterId, UpscalerProfileId = 1 },
            cancellationToken: ct
        );
        ClaimedTaskLease? firstLease = await _scheduler.WaitAndClaimForWorkerAsync(workerId, ct);
        Assert.NotNull(firstLease);
        int firstAttempt = firstLease.Task.Attempt;

        IReadOnlyList<int> released = await _scheduler.DisconnectWorkerAsync(
            workerId,
            "shutdown",
            ct
        );
        Assert.Equal([enqueued.Id], released);

        // Worker reconnects and re-claims the task at a newer Attempt.
        _scheduler.RegisterWorker(MakeReg());
        ClaimedTaskLease? secondLease = await _scheduler.WaitAndClaimForWorkerAsync(workerId, ct);
        Assert.NotNull(secondLease);
        Assert.True(secondLease.Task.Attempt > firstAttempt);

        // A delayed release carrying the old Attempt must be ignored.
        bool staleReleased = await _scheduler.ReleaseTaskForPauseAsync(
            enqueued.Id,
            "stale disconnect",
            ct,
            expectedWorkerId: workerId,
            expectedAttempt: firstAttempt
        );
        Assert.False(staleReleased);
        Assert.NotNull(_scheduler.GetActiveLease(enqueued.Id));
        Assert.Equal(
            secondLease.Task.Attempt,
            _scheduler.GetActiveLease(enqueued.Id)!.Task.Attempt
        );

        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask row = await db
            .PersistedTasks.AsNoTracking()
            .SingleAsync(t => t.Id == enqueued.Id, ct);
        Assert.Equal(PersistedTaskStatus.Processing, row.Status);
        Assert.Equal(workerId, row.AssignedWorkerId);
        Assert.Equal(secondLease.Task.Attempt, row.Attempt);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisconnectWorker_AfterGetTaskForWorkerAsync_UntracksReleasedTaskFromProcessor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string workerId = "tracked-remote-worker";
        await _taskQueue.EnqueueAsync(
            new UpscalePagesTask { ChapterId = _chapterId, UpscalerProfileId = 1 }
        );
        int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;
        var serviceCts = new CancellationTokenSource();

        _scheduler.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = workerId,
                GroupId = $"remote:{workerId}",
                Kind = WorkerKind.Remote,
                DisplayName = "Tracked Remote",
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.MlUpscale,
                },
                GroupCapacity = 1,
                MaxHeavyInGroup = 1,
                ReservedLightSlotsInGroup = 0,
                ObeysQuietHours = false,
                LeaseDuration = TimeSpan.FromMinutes(1),
            }
        );

        await _processor.StartAsync(serviceCts.Token);
        try
        {
            PersistedTask? claimed = await _processor.GetTaskForWorkerAsync(workerId, ct);
            Assert.NotNull(claimed);
            Assert.Equal(taskId, claimed.Id);
            Assert.True(_processor.IsRunningRemotely(taskId));

            UpscalingDistributionService service = CreateService();
            DisconnectWorkerResponse response = await service.DisconnectWorker(
                new DisconnectWorkerRequest { WorkerId = workerId, Reason = "shutdown" },
                Substitute.For<ServerCallContext>()
            );

            Assert.True(response.Acknowledged);
            Assert.Equal(1, response.ReleasedTasks);
            Assert.False(_processor.IsRunningRemotely(taskId));
            Assert.False(_scheduler.IsWorkerOnline(workerId));
            Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
        }
        finally
        {
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveFromRunningTasks_GuardsByWorkerIdAndAttempt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _taskQueue.EnqueueAsync(
            new UpscalePagesTask { ChapterId = _chapterId, UpscalerProfileId = 1 }
        );
        int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;
        var serviceCts = new CancellationTokenSource();
        _scheduler.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "worker-new",
                GroupId = "remote:worker-new",
                Kind = WorkerKind.Remote,
                DisplayName = "New",
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.MlUpscale,
                },
                GroupCapacity = 1,
                MaxHeavyInGroup = 1,
                ReservedLightSlotsInGroup = 0,
                ObeysQuietHours = false,
                LeaseDuration = TimeSpan.FromMinutes(1),
            }
        );

        await _processor.StartAsync(serviceCts.Token);
        try
        {
            PersistedTask? claimed = await _processor.GetTaskForWorkerAsync("worker-new", ct);
            Assert.NotNull(claimed);
            Assert.Equal(taskId, claimed.Id);

            Assert.False(_processor.RemoveFromRunningTasks(taskId, "worker-old", claimed.Attempt));
            Assert.False(
                _processor.RemoveFromRunningTasks(taskId, "worker-new", claimed.Attempt - 1)
            );
            Assert.True(_processor.IsRunningRemotely(taskId));

            Assert.True(_processor.RemoveFromRunningTasks(taskId, "worker-new", claimed.Attempt));
            Assert.False(_processor.IsRunningRemotely(taskId));
        }
        finally
        {
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HandleWorkerRemovedAsync_WhenEphemeralWorkerReconnected_PreservesSettingsRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var workerSettings = new WorkerSettingsService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<ILogger<WorkerSettingsService>>()
        );
        await workerSettings.EnsureLoadedAsync(ct);

        const string workerId = "ephemeral-fast-reconnect";
        await workerSettings.RecordWorkerHeartbeatAsync(workerId, "Eph", isEphemeral: true, ct);

        await workerSettings.HandleWorkerRemovedAsync(
            workerId,
            isEphemeral: true,
            cancellationToken: ct,
            isStillOnline: () => true
        );
        Assert.NotNull(workerSettings.TryGetWorkerSettings(workerId));

        await workerSettings.HandleWorkerRemovedAsync(
            workerId,
            isEphemeral: true,
            cancellationToken: ct,
            isStillOnline: () => false
        );
        Assert.Null(workerSettings.TryGetWorkerSettings(workerId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequestUpscaleTaskWithHint_LegacyWorkerWithoutPrefetchCapacity_KeepsSlotCountAsGroupCapacity()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var serviceCts = new CancellationTokenSource();
        await _processor.StartAsync(serviceCts.Token);
        try
        {
            UpscalingDistributionService service = CreateService();
            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            callCts.CancelAfter(TimeSpan.FromMilliseconds(150));
            ServerCallContext callContext = Substitute.For<ServerCallContext>();
            callContext.CancellationToken.Returns(callCts.Token);

            UpscaleTaskDelegationResponse response = await service.RequestUpscaleTaskWithHint(
                new RequestTaskRequest
                {
                    WorkerId = "legacy-worker",
                    GroupId = "remote:legacy-worker",
                    SlotCount = 2,
                    Prefetch = true,
                },
                callContext
            );

            Assert.Equal(-1, response.TaskId);
            WorkerStatusSnapshot snapshot = Assert.Single(_scheduler.GetWorkersSnapshot(), w =>
                w.WorkerId == "legacy-worker"
            );
            Assert.Equal(2, snapshot.GroupCapacity);
            Assert.Equal(0, snapshot.PrefetchCapacity);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequestUpscaleTaskWithHint_SeparatePrefetchCapacity_SetsIsPrefetchOnSecondLease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var serviceCts = new CancellationTokenSource();
        int secondChapterId;
        await using (ApplicationDbContext ctx = await _database.CreateContextAsync(ct))
        {
            Manga manga = await ctx.MangaSeries.FirstAsync(ct);
            Library library = await ctx.Libraries.FirstAsync(ct);
            var secondChapter = new Chapter
            {
                FileName = "ch2.cbz",
                RelativePath = "Series/Ch2.cbz",
                Manga = manga,
                IsUpscaled = false,
            };
            ctx.Chapters.Add(secondChapter);
            await ctx.SaveChangesAsync(ct);
            secondChapterId = secondChapter.Id;

            string secondPath = Path.Combine(
                library.NotUpscaledLibraryPath,
                secondChapter.RelativePath
            );
            Directory.CreateDirectory(Path.GetDirectoryName(secondPath)!);
            await File.WriteAllTextAsync(secondPath, "source-2", ct);
        }

        await _taskQueue.EnqueueAsync(
            new DetectSplitCandidatesTask { ChapterId = _chapterId, DetectorVersion = 1 }
        );
        await _taskQueue.EnqueueAsync(
            new DetectSplitCandidatesTask { ChapterId = secondChapterId, DetectorVersion = 1 }
        );
        await _processor.StartAsync(serviceCts.Token);
        try
        {
            UpscalingDistributionService service = CreateService();
            RequestTaskRequest MakeReq() =>
                new()
                {
                    WorkerId = "modern-worker",
                    GroupId = "remote:modern-worker",
                    SlotCount = 1,
                    PrefetchCapacity = 1,
                    Prefetch = true,
                    Capabilities =
                    {
                        TaskCapabilities.MlUpscale,
                        TaskCapabilities.MlSplitDetect,
                        TaskCapabilities.DetectorVersion(1),
                    },
                };

            ServerCallContext MakeContext()
            {
                ServerCallContext ctx = Substitute.For<ServerCallContext>();
                ctx.CancellationToken.Returns(ct);
                return ctx;
            }

            UpscaleTaskDelegationResponse first = await service.RequestUpscaleTaskWithHint(
                MakeReq(),
                MakeContext()
            );
            Assert.True(first.TaskId > 0);
            Assert.False(first.IsPrefetch);

            UpscaleTaskDelegationResponse second = await service.RequestUpscaleTaskWithHint(
                MakeReq(),
                MakeContext()
            );
            Assert.True(second.TaskId > 0);
            Assert.True(second.IsPrefetch);

            WorkerStatusSnapshot snapshot = Assert.Single(_scheduler.GetWorkersSnapshot(), w =>
                w.WorkerId == "modern-worker"
            );
            Assert.Equal(1, snapshot.GroupCapacity);
            Assert.Equal(1, snapshot.GroupUsedSlots);
            Assert.Equal(1, snapshot.PrefetchCapacity);
            Assert.Equal(1, snapshot.PrefetchUsedSlots);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);
        }
    }

    private UpscalingDistributionService CreateService(
        WorkerSettingsService? workerSettings = null
    ) =>
        new(
            _processor,
            _serviceDbContext,
            new DeletionMarkerService(),
            Substitute.For<IFileSystem>(),
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<ISplitProcessingService>(),
            Substitute.For<IPageSpoolStore>(),
            new PageContextCache(),
            Substitute.For<IUpscalerJsonHandlingService>(),
            Substitute.For<IMetadataHandlingService>(),
            Substitute.For<IImageResizeService>(),
            _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            Substitute.For<IChapterUpscaleMetadataService>(),
            Substitute.For<IChapterUpscaleSyncService>(),
            Substitute.For<ILogger<UpscalingDistributionService>>(),
            _scheduler,
            new JobStagingStore(
                new PageSpoolStore(
                    _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
                    Substitute.For<ILogger<PageSpoolStore>>()
                ),
                Substitute.For<ILogger<JobStagingStore>>()
            ),
            workerSettings
        );

    private async Task<PersistedTaskStatus?> GetStatusAsync(int id)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask? task = await db
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, TestContext.Current.CancellationToken);
        return task?.Status;
    }
}
