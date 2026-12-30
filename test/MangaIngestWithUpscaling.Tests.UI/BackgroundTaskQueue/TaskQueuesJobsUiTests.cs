using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using MangaIngestWithUpscaling.Components.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI.BackgroundTaskQueue;

public class TaskQueuesJobsUiTests : BunitContext
{
    [Fact]
    public async Task TaskQueues_RendersWorkersSpoolBadgeActiveJobsAndTerminalHistory()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        JSInterop.Mode = JSRuntimeMode.Loose;

        string dbName = $"task-queues-ui-{Guid.NewGuid():N}";
        var dbServices = new ServiceCollection();
        dbServices.AddDbContext<ApplicationDbContext>(options =>
            options.UseInMemoryDatabase(dbName)
        );
        await using ServiceProvider dbProvider = dbServices.BuildServiceProvider();
        IServiceScopeFactory scopeFactory = dbProvider.GetRequiredService<IServiceScopeFactory>();

        await using (AsyncServiceScope seedScope = dbProvider.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.TaskJobs.Add(
                new TaskJob
                {
                    Kind = "Upscale",
                    Status = TaskJobStatus.Completed,
                    Origin = "Manual",
                    CreatedAt = DateTime.UtcNow.AddMinutes(-5),
                    FinishedAt = DateTime.UtcNow.AddMinutes(-1),
                }
            );
            await db.SaveChangesAsync(ct);
        }

        Services.AddMudServices();
        Services.AddSingleton<TimeProvider>(TimeProvider.System);
        Services.AddSingleton(Substitute.For<IQuietHoursGate>());
        Services.AddSingleton<IStringLocalizer<TaskQueues>>(new MockStringLocalizer<TaskQueues>());
        Services.AddSingleton<IStringLocalizer<TaskTable>>(new MockStringLocalizer<TaskTable>());
        Services.AddSingleton(CreateStubDescriberFactory());
        Services.AddSingleton(Substitute.For<ILogger<TaskQueues>>());
        Services.AddSingleton(Substitute.For<ILogger<TaskTable>>());

        var spoolAdmission = new SpoolAdmissionController(() => 950, () => 1000);
        using var scheduler = new UnifiedTaskScheduler(
            scopeFactory,
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            spoolAdmission,
            NullLogger<UnifiedTaskScheduler>.Instance
        );
        scheduler.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "local-gpu-0",
                GroupId = "local-gpu-0",
                Kind = WorkerKind.Local,
                DisplayName = "Local GPU",
                Capabilities = new HashSet<string> { TaskCapabilities.MlUpscale },
            }
        );

        var queue = new TaskQueue(scopeFactory, NullLogger<TaskQueue>.Instance, scheduler);
        var persistence = new TaskPersistenceService(scopeFactory);
        var dist = new DistributedUpscaleTaskProcessor(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<DistributedUpscaleTaskProcessor>.Instance,
            persistence,
            scheduler
        );
        using var registry = new TaskRegistry(
            scopeFactory,
            queue,
            dist,
            scheduler,
            NullLogger<TaskRegistry>.Instance
        );
        await registry.StartAsync(ct);

        await scheduler.EnqueueUpscaleJobAsync(
            chapterId: 1,
            upscalerProfileId: 1,
            updateIfProfileNew: false,
            friendlyEntryName: "Chapter 1",
            cancellationToken: ct
        );

        Services.AddSingleton(queue);
        Services.AddSingleton(dist);
        Services.AddSingleton(registry);

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Local GPU", cut.Markup);
            Assert.Contains("spool-pressure-badge", cut.Markup);
            Assert.Contains("active-jobs-panel", cut.Markup);
            Assert.Contains("job-history-panel", cut.Markup);
            Assert.Contains("UpscalePagesTask", cut.Markup);
        });

        await registry.StopAsync(ct);
    }

    [Fact]
    public async Task TaskQueues_ActiveJob_ExpandsStepsShowsCapabilitiesAndCancelsJob()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        JSInterop.Mode = JSRuntimeMode.Loose;

        string dbName = $"task-queues-ui-expand-{Guid.NewGuid():N}";
        var dbServices = new ServiceCollection();
        dbServices.AddDbContext<ApplicationDbContext>(options =>
            options.UseInMemoryDatabase(dbName)
        );
        await using ServiceProvider dbProvider = dbServices.BuildServiceProvider();
        IServiceScopeFactory scopeFactory = dbProvider.GetRequiredService<IServiceScopeFactory>();

        Services.AddMudServices();
        Services.AddSingleton<TimeProvider>(TimeProvider.System);
        Services.AddSingleton(Substitute.For<IQuietHoursGate>());
        Services.AddSingleton<IStringLocalizer<TaskQueues>>(new MockStringLocalizer<TaskQueues>());
        Services.AddSingleton<IStringLocalizer<TaskTable>>(new MockStringLocalizer<TaskTable>());
        Services.AddSingleton(CreateStubDescriberFactory());
        Services.AddSingleton(Substitute.For<ILogger<TaskQueues>>());
        Services.AddSingleton(Substitute.For<ILogger<TaskTable>>());

        var spoolAdmission = new SpoolAdmissionController(() => 0, () => 1000);
        using var scheduler = new UnifiedTaskScheduler(
            scopeFactory,
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            spoolAdmission,
            NullLogger<UnifiedTaskScheduler>.Instance
        );
        var queue = new TaskQueue(scopeFactory, NullLogger<TaskQueue>.Instance, scheduler);
        var persistence = new TaskPersistenceService(scopeFactory);
        var dist = new DistributedUpscaleTaskProcessor(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<DistributedUpscaleTaskProcessor>.Instance,
            persistence,
            scheduler
        );
        using var registry = new TaskRegistry(
            scopeFactory,
            queue,
            dist,
            scheduler,
            NullLogger<TaskRegistry>.Instance
        );
        await registry.StartAsync(ct);

        TaskJob job = await scheduler.EnqueueUpscaleJobAsync(
            chapterId: 7,
            upscalerProfileId: 1,
            updateIfProfileNew: false,
            friendlyEntryName: "Chapter 7",
            cancellationToken: ct
        );

        Services.AddSingleton(queue);
        Services.AddSingleton(dist);
        Services.AddSingleton(registry);

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find($"[data-testid='toggle-active-job-{job.Id}']"));
            Assert.NotNull(cut.Find($"[data-testid='cancel-job-{job.Id}']"));
        });

        await cut.InvokeAsync(() =>
            cut.Find($"[data-testid='toggle-active-job-{job.Id}']").Click()
        );

        cut.WaitForAssertion(() =>
        {
            var stepsPanel = cut.Find($"[data-testid='job-steps-{job.Id}']");
            Assert.Contains(TaskCapabilities.MlUpscale, stepsPanel.TextContent);
            Assert.Contains("UpscalePagesTask", stepsPanel.TextContent);
        });

        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-job-{job.Id}']").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll($"[data-testid='cancel-job-{job.Id}']"));
        });

        await registry.StopAsync(ct);
    }

    [Fact]
    public async Task TaskQueues_DependencyGraph_RendersDependencyAndLockWaitEdgesAndInspector()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        JSInterop.Mode = JSRuntimeMode.Loose;

        string dbName = $"task-queues-ui-graph-{Guid.NewGuid():N}";
        var dbServices = new ServiceCollection();
        dbServices.AddDbContext<ApplicationDbContext>(options =>
            options.UseInMemoryDatabase(dbName)
        );
        await using ServiceProvider dbProvider = dbServices.BuildServiceProvider();
        IServiceScopeFactory scopeFactory = dbProvider.GetRequiredService<IServiceScopeFactory>();

        Services.AddMudServices();
        Services.AddSingleton<TimeProvider>(TimeProvider.System);
        Services.AddSingleton(Substitute.For<IQuietHoursGate>());
        Services.AddSingleton<IStringLocalizer<TaskQueues>>(new MockStringLocalizer<TaskQueues>());
        Services.AddSingleton<IStringLocalizer<TaskTable>>(new MockStringLocalizer<TaskTable>());
        Services.AddSingleton(CreateStubDescriberFactory());
        Services.AddSingleton(Substitute.For<ILogger<TaskQueues>>());
        Services.AddSingleton(Substitute.For<ILogger<TaskTable>>());

        var spoolAdmission = new SpoolAdmissionController(() => 0, () => 1000);
        using var scheduler = new UnifiedTaskScheduler(
            scopeFactory,
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            spoolAdmission,
            NullLogger<UnifiedTaskScheduler>.Instance
        );
        var queue = new TaskQueue(scopeFactory, NullLogger<TaskQueue>.Instance, scheduler);
        var persistence = new TaskPersistenceService(scopeFactory);
        var dist = new DistributedUpscaleTaskProcessor(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<DistributedUpscaleTaskProcessor>.Instance,
            persistence,
            scheduler
        );
        using var registry = new TaskRegistry(
            scopeFactory,
            queue,
            dist,
            scheduler,
            NullLogger<TaskRegistry>.Instance
        );
        await registry.StartAsync(ct);

        TaskJob job1 = await scheduler.EnqueueUpscaleJobAsync(
            chapterId: 42,
            upscalerProfileId: 1,
            updateIfProfileNew: false,
            friendlyEntryName: "Chapter 42",
            cancellationToken: ct
        );
        await scheduler.EnqueueUpscaleJobAsync(
            chapterId: 42,
            upscalerProfileId: 2,
            updateIfProfileNew: false,
            friendlyEntryName: "Chapter 42 Retry",
            cancellationToken: ct
        );

        Services.AddSingleton(queue);
        Services.AddSingleton(dist);
        Services.AddSingleton(registry);

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("dependency-graph-panel", cut.Markup);
            Assert.NotEmpty(cut.FindAll(".edge-path-dep"));
        });

        int firstTaskId = job1.Tasks.OrderBy(t => t.Order).ThenBy(t => t.Id).First().Id;
        await cut.InvokeAsync(() => cut.Find($"[data-testid='graph-node-{firstTaskId}']").Click());

        cut.WaitForAssertion(() =>
        {
            var inspector = cut.Find("[data-testid='graph-inspector']");
            Assert.Contains($"#{firstTaskId}", inspector.TextContent);
        });

        await registry.StopAsync(ct);
    }

    [Fact]
    public async Task FailedJobCard_ShowsDeleteButtonAndRemovesJobOnClick()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        JSInterop.Mode = JSRuntimeMode.Loose;

        string dbName = $"task-queues-ui-delete-failed-{Guid.NewGuid():N}";
        var dbServices = new ServiceCollection();
        dbServices.AddDbContext<ApplicationDbContext>(options =>
            options.UseInMemoryDatabase(dbName)
        );
        await using ServiceProvider dbProvider = dbServices.BuildServiceProvider();
        IServiceScopeFactory scopeFactory = dbProvider.GetRequiredService<IServiceScopeFactory>();

        Services.AddMudServices();
        Services.AddSingleton<TimeProvider>(TimeProvider.System);
        Services.AddSingleton(Substitute.For<IQuietHoursGate>());
        Services.AddSingleton<IStringLocalizer<TaskQueues>>(new MockStringLocalizer<TaskQueues>());
        Services.AddSingleton<IStringLocalizer<TaskTable>>(new MockStringLocalizer<TaskTable>());
        Services.AddSingleton(CreateStubDescriberFactory());
        Services.AddSingleton(Substitute.For<ILogger<TaskQueues>>());
        Services.AddSingleton(Substitute.For<ILogger<TaskTable>>());

        var spoolAdmission = new SpoolAdmissionController(() => 0, () => 1_000_000_000);
        using var scheduler = new UnifiedTaskScheduler(
            scopeFactory,
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            spoolAdmission,
            NullLogger<UnifiedTaskScheduler>.Instance
        );
        var queue = new TaskQueue(scopeFactory, NullLogger<TaskQueue>.Instance, scheduler);
        var persistence = new TaskPersistenceService(scopeFactory);
        var dist = new DistributedUpscaleTaskProcessor(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<DistributedUpscaleTaskProcessor>.Instance,
            persistence,
            scheduler
        );
        using var registry = new TaskRegistry(
            scopeFactory,
            queue,
            dist,
            scheduler,
            NullLogger<TaskRegistry>.Instance
        );
        await registry.StartAsync(ct);

        TaskJob job = await scheduler.EnqueueUpscaleJobAsync(
            chapterId: 77,
            upscalerProfileId: 1,
            updateIfProfileNew: false,
            friendlyEntryName: "Failed Chapter 77",
            cancellationToken: ct
        );
        List<PersistedTask> steps = job.Tasks.OrderBy(t => t.Order).ThenBy(t => t.Id).ToList();
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask first = await db.PersistedTasks.SingleAsync(t => t.Id == steps[0].Id, ct);
            first.Status = PersistedTaskStatus.Failed;
            first.RetryCount = first.Data.RetryFor;
            first.ErrorSummary = "Test failure";
            foreach (PersistedTask later in steps.Skip(1))
            {
                PersistedTask row = await db.PersistedTasks.SingleAsync(t => t.Id == later.Id, ct);
                row.Status = PersistedTaskStatus.Canceled;
            }

            TaskJob dbJob = await db.TaskJobs.SingleAsync(j => j.Id == job.Id, ct);
            dbJob.Status = TaskJobStatus.Failed;
            await db.SaveChangesAsync(ct);

            dbJob = await db
                .TaskJobs.AsNoTracking()
                .Include(j => j.Tasks)
                .SingleAsync(j => j.Id == job.Id, ct);
            await registry.OnJobChanged(dbJob);
        }

        Services.AddSingleton(queue);
        Services.AddSingleton(dist);
        Services.AddSingleton(registry);

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find($"[data-testid='delete-job-{job.Id}']"));
            Assert.Empty(cut.FindAll($"[data-testid='cancel-job-{job.Id}']"));
        });

        await cut.InvokeAsync(() => cut.Find($"[data-testid='delete-job-{job.Id}']").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll($"[data-testid='active-job-card-{job.Id}']"));
        });

        using (IServiceScope verifyScope = scopeFactory.CreateScope())
        {
            var verify = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.False(await verify.TaskJobs.AnyAsync(j => j.Id == job.Id, ct));
            Assert.False(await verify.PersistedTasks.AnyAsync(t => t.JobId == job.Id, ct));
        }

        await registry.StopAsync(ct);
    }

    private static ITaskDescriberFactory CreateStubDescriberFactory()
    {
        var describer = Substitute.For<
            ITaskDescriber<MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.BaseTask>
        >();
        describer
            .GetTitleAsync(
                Arg.Any<MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.BaseTask>()
            )
            .Returns(Task.FromResult("Stub Task Title"));
        var factory = Substitute.For<ITaskDescriberFactory>();
        factory
            .GetDescriber(
                Arg.Any<MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.BaseTask>()
            )
            .Returns(describer);
        return factory;
    }
}
