using System;
using System.Collections.Generic;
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
        Services.AddSingleton(Substitute.For<ITaskDescriberFactory>());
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
        var std = new StandardTaskProcessor(
            queue,
            scopeFactory,
            NullLogger<StandardTaskProcessor>.Instance,
            persistence
        );
        var up = new UpscaleTaskProcessor(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<UpscaleTaskProcessor>.Instance,
            persistence,
            new PreprocessedInputCache(),
            Substitute.For<IQuietHoursGate>()
        );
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
            std,
            up,
            dist,
            NullLogger<TaskRegistry>.Instance,
            scheduler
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
        Services.AddSingleton(Substitute.For<ITaskDescriberFactory>());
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
        var std = new StandardTaskProcessor(
            queue,
            scopeFactory,
            NullLogger<StandardTaskProcessor>.Instance,
            persistence
        );
        var up = new UpscaleTaskProcessor(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<UpscaleTaskProcessor>.Instance,
            persistence,
            new PreprocessedInputCache(),
            Substitute.For<IQuietHoursGate>()
        );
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
            std,
            up,
            dist,
            NullLogger<TaskRegistry>.Instance,
            scheduler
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
}
