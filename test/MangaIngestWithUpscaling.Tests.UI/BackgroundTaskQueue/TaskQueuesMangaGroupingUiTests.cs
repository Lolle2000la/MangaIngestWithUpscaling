using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using Bunit;
using MangaIngestWithUpscaling.Components.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI.BackgroundTaskQueue;

public class TaskQueuesMangaGroupingUiTests : BunitContext
{
    private const string VerboseChapterTitleMarker = "VERBOSE_DESCRIBED_TASK";

    private sealed class GroupingTestLocalizer : IStringLocalizer<TaskQueues>
    {
        private static readonly Dictionary<string, string> Strings = new(StringComparer.Ordinal)
        {
            ["Group_JobCount"] = "×{0}",
            ["Group_MoreChapters"] = "+{0} more",
            ["Group_MoreNotes"] = "(+{0} more)",
            ["ExpandGroup"] = "Show chapters",
            ["CollapseGroup"] = "Hide chapters",
            ["Action_RunNow"] = "Run Now",
            ["Action_RunNextInGroup"] = "Run next job in group",
            ["Action_RunAllInGroup"] = "Run all {0} jobs in group",
            ["Action_Retry"] = "Retry",
            ["Action_RetryAll"] = "Retry all",
            ["Action_CancelAll"] = "Cancel all",
            ["Group_SelectAll"] = "Select all {0} jobs in group",
            ["Snackbar_RetriedJobs"] = "Queued retry for {0} step(s).",
            ["Error_RetryGroup"] = "Failed to retry {0} step(s): {1}",
            ["Error_CancelGroup"] = "Failed to cancel {0} job(s): {1}",
            ["CancelJob"] = "Cancel job",
            ["JobStatus_Pending"] = "Pending",
            ["JobStatus_Processing"] = "Processing",
            ["JobStatus_Failed"] = "Failed",
            ["JobStatus_Canceled"] = "Canceled",
            ["JobKind_Upscale"] = "Upscale",
            ["JobKind_RepairUpscale"] = "Repair Upscale",
            ["Bulk_SelectedCount"] = "{0} selected",
        };

        public LocalizedString this[string name] =>
            Strings.TryGetValue(name, out string? value)
                ? new LocalizedString(name, value)
                : new LocalizedString(name, name, resourceNotFound: true);

        public LocalizedString this[string name, params object[] arguments]
        {
            get
            {
                LocalizedString template = this[name];
                return template.ResourceNotFound
                    ? new LocalizedString(name, name, resourceNotFound: true)
                    : new LocalizedString(
                        name,
                        string.Format(template.Value, arguments),
                        resourceNotFound: false
                    );
            }
        }

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) =>
            Strings.Select(kvp => new LocalizedString(kvp.Key, kvp.Value));
    }

    private sealed class TestFixture : IAsyncDisposable
    {
        public required ServiceProvider DbProvider { get; init; }
        public required IServiceScopeFactory ScopeFactory { get; init; }
        public required IDbContextFactory<ApplicationDbContext> DbFactory { get; init; }
        public required UnifiedTaskScheduler Scheduler { get; init; }
        public required TaskQueue Queue { get; init; }
        public required DistributedUpscaleTaskProcessor Dist { get; init; }
        public required TaskRegistry Registry { get; init; }
        public required ITaskDescriberFactory DescriberFactory { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Registry.StopAsync(CancellationToken.None);
            Registry.Dispose();
            Scheduler.Dispose();
            await DbProvider.DisposeAsync();
        }
    }

    private async Task<TestFixture> CreateFixtureAsync(
        Action<ApplicationDbContext> seed,
        CancellationToken ct,
        ISnackbar? snackbar = null,
        ITaskLockService? taskLockService = null
    )
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        string dbName = $"task-queues-grouping-{Guid.NewGuid():N}";

        var dbServices = new ServiceCollection();
        dbServices.AddDbContext<ApplicationDbContext>(options =>
            options.UseInMemoryDatabase(dbName)
        );
        dbServices.AddDbContextFactory<ApplicationDbContext>(options =>
            options.UseInMemoryDatabase(dbName)
        );
        ServiceProvider dbProvider = dbServices.BuildServiceProvider();
        IServiceScopeFactory scopeFactory = dbProvider.GetRequiredService<IServiceScopeFactory>();
        IDbContextFactory<ApplicationDbContext> dbFactory = dbProvider.GetRequiredService<
            IDbContextFactory<ApplicationDbContext>
        >();

        await using (AsyncServiceScope seedScope = dbProvider.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            seed(db);
            await db.SaveChangesAsync(ct);
        }

        ITaskDescriberFactory describerFactory = CreateDescriberFactory();

        Services.AddMudServices();
        if (snackbar is not null)
        {
            Services.AddSingleton(snackbar);
        }
        Services.AddSingleton<TimeProvider>(TimeProvider.System);
        Services.AddSingleton(Substitute.For<IQuietHoursGate>());
        Services.AddSingleton<IStringLocalizer<TaskQueues>>(new GroupingTestLocalizer());
        Services.AddSingleton<IStringLocalizer<TaskTable>>(new MockStringLocalizer<TaskTable>());
        Services.AddSingleton(describerFactory);
        Services.AddSingleton(new TaskTitleBatchLoader(describerFactory, dbFactory));
        Services.AddSingleton(Substitute.For<ILogger<TaskQueues>>());
        Services.AddSingleton(Substitute.For<ILogger<TaskTable>>());

        var spoolAdmission = new SpoolAdmissionController(() => 0, () => 1000);
        var scheduler = new UnifiedTaskScheduler(
            scopeFactory,
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            spoolAdmission,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedTaskScheduler>.Instance,
            taskLockService: taskLockService
        );
        var queue = new TaskQueue(
            scopeFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskQueue>.Instance,
            scheduler
        );
        var persistence = new TaskPersistenceService(scopeFactory);
        var dist = new DistributedUpscaleTaskProcessor(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            Microsoft
                .Extensions
                .Logging
                .Abstractions
                .NullLogger<DistributedUpscaleTaskProcessor>
                .Instance,
            persistence,
            scheduler
        );
        var registry = new TaskRegistry(
            scopeFactory,
            queue,
            dist,
            scheduler,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskRegistry>.Instance
        );
        await registry.StartAsync(ct);

        Services.AddSingleton(queue);
        Services.AddSingleton(dist);
        Services.AddSingleton(registry);

        return new TestFixture
        {
            DbProvider = dbProvider,
            ScopeFactory = scopeFactory,
            DbFactory = dbFactory,
            Scheduler = scheduler,
            Queue = queue,
            Dist = dist,
            Registry = registry,
            DescriberFactory = describerFactory,
        };
    }

    private static ITaskDescriberFactory CreateDescriberFactory()
    {
        var describer = Substitute.For<ITaskDescriber<BaseTask>>();
        describer
            .When(d => d.CollectLookupKeys(Arg.Any<BaseTask>(), Arg.Any<TaskTitleLookupKeys>()))
            .Do(ci =>
            {
                var task = (BaseTask)ci[0];
                var keys = (TaskTitleLookupKeys)ci[1];
                if (task is IChapterTask chapterTask && chapterTask.ChapterId > 0)
                {
                    keys.ChapterIds.Add(chapterTask.ChapterId);
                }
            });
        describer
            .TryFormatTitle(Arg.Any<BaseTask>(), Arg.Any<TaskTitleLookupData>())
            .Returns(ci =>
            {
                var task = (BaseTask)ci[0];
                return task is RenameMangaTask rename
                    ? $"Rename Manga: {rename.TargetTitle}"
                    : $"{VerboseChapterTitleMarker} {task.GetType().Name}";
            });
        describer
            .GetTitleAsync(Arg.Any<BaseTask>())
            .Returns(ci =>
            {
                var task = (BaseTask)ci[0];
                return Task.FromResult(
                    task is RenameMangaTask rename
                        ? $"Rename Manga: {rename.TargetTitle}"
                        : $"{VerboseChapterTitleMarker} {task.GetType().Name}"
                );
            });

        var factory = Substitute.For<ITaskDescriberFactory>();
        factory.GetDescriber(Arg.Any<BaseTask>()).Returns(describer);
        return factory;
    }

    private static void SeedMangaAndChapters(
        ApplicationDbContext db,
        params (int MangaId, string Title, (int ChapterId, string FileName)[] Chapters)[] entries
    )
    {
        var library = new Library { Id = 1, Name = "Main Library" };
        db.Libraries.Add(library);
        foreach (var (mangaId, title, chapters) in entries)
        {
            var manga = new Manga
            {
                Id = mangaId,
                PrimaryTitle = title,
                LibraryId = 1,
                Library = library,
            };
            db.MangaSeries.Add(manga);
            foreach (var (chapterId, fileName) in chapters)
            {
                db.Chapters.Add(
                    new Chapter
                    {
                        Id = chapterId,
                        MangaId = mangaId,
                        Manga = manga,
                        FileName = fileName,
                        RelativePath = fileName,
                    }
                );
            }
        }
    }

    private static async Task SetJobAndFirstStepStatusAsync(
        TestFixture fixture,
        int jobId,
        TaskJobStatus jobStatus,
        PersistedTaskStatus stepStatus,
        string? workerId,
        CancellationToken ct
    )
    {
        await using AsyncServiceScope scope = fixture.DbProvider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        TaskJob job = await db.TaskJobs.Include(j => j.Tasks).SingleAsync(j => j.Id == jobId, ct);
        job.Status = jobStatus;
        PersistedTask firstStep = job.Tasks.OrderBy(t => t.Order).ThenBy(t => t.Id).First();
        firstStep.Status = stepStatus;
        if (workerId is not null)
        {
            firstStep.AssignedWorkerId = workerId;
        }
        await db.SaveChangesAsync(ct);
        TaskJob detached = await db
            .TaskJobs.AsNoTracking()
            .Include(j => j.Tasks)
                .ThenInclude(t => t.Dependencies)
            .Include(j => j.Tasks)
                .ThenInclude(t => t.Locks)
            .SingleAsync(j => j.Id == jobId, ct);
        await fixture.Registry.OnJobChanged(detached);
    }

    [Fact]
    public async Task SingleChapterJob_ShowsMangaTitleAndChapterFileName_WithoutTaskTypeVerb()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await using TestFixture fixture = await CreateFixtureAsync(
            db => SeedMangaAndChapters(db, (10, "One Piece", [(101, "Ch. 1.cbz")])),
            ct
        );

        TaskJob chapterJob = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            chapterId: 101,
            upscalerProfileId: 1,
            friendlyEntryName: "Ch. 1.cbz",
            cancellationToken: ct
        );
        TaskJob renameJob = await fixture.Scheduler.EnqueueJobAsync(
            kind: "RenameManga",
            origin: "Manual",
            steps: [new NewTaskSpec(new RenameMangaTask(10, "One Piece DX", false, "op-rename"))],
            cancellationToken: ct
        );

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            IElement chapterCard = cut.Find($"[data-testid='active-job-card-{chapterJob.Id}']");
            IElement titleEl = chapterCard.QuerySelector(".tq-job-title")!;
            Assert.Contains("One Piece", titleEl.TextContent);
            Assert.Contains("Ch. 1.cbz", titleEl.TextContent);
            Assert.DoesNotContain(VerboseChapterTitleMarker, titleEl.TextContent);

            // Non-chapter jobs keep the describer title fallback.
            IElement renameCard = cut.Find($"[data-testid='active-job-card-{renameJob.Id}']");
            Assert.Contains("Rename Manga: One Piece DX", renameCard.TextContent);
        });
    }

    [Fact]
    public async Task PendingJobs_GroupOnlyAdjacentSameMangaAndKind_PreservingQueueOrder()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await using TestFixture fixture = await CreateFixtureAsync(
            db =>
                SeedMangaAndChapters(
                    db,
                    (
                        10,
                        "Berserk",
                        [
                            (101, "Ch 1.cbz"),
                            (102, "Ch 2.cbz"),
                            (103, "Ch 3.cbz"),
                            (104, "Ch 4.cbz"),
                            (105, "Ch 5.cbz"),
                        ]
                    ),
                    (20, "Vagabond", [(201, "Vol 1.cbz")])
                ),
            ct
        );

        TaskJob b1 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            101,
            1,
            friendlyEntryName: "Ch 1.cbz",
            cancellationToken: ct
        );
        await fixture.Scheduler.EnqueueUpscaleJobAsync(
            102,
            1,
            friendlyEntryName: "Ch 2.cbz",
            cancellationToken: ct
        );
        await fixture.Scheduler.EnqueueUpscaleJobAsync(
            103,
            1,
            friendlyEntryName: "Ch 3.cbz",
            cancellationToken: ct
        );
        await fixture.Scheduler.EnqueueUpscaleJobAsync(
            104,
            1,
            friendlyEntryName: "Ch 4.cbz",
            cancellationToken: ct
        );
        TaskJob v1 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            201,
            1,
            friendlyEntryName: "Vol 1.cbz",
            cancellationToken: ct
        );
        TaskJob b5 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            105,
            1,
            friendlyEntryName: "Ch 5.cbz",
            cancellationToken: ct
        );

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            IElement pendingSection = cut.Find("[data-testid='section-pending']");
            List<string> cardTestIds = pendingSection
                .QuerySelectorAll("article.tq-job-card")
                .Select(el => el.GetAttribute("data-testid")!)
                .ToList();

            Assert.Equal(
                [
                    $"active-job-group-{b1.Id}",
                    $"active-job-card-{v1.Id}",
                    $"active-job-card-{b5.Id}",
                ],
                cardTestIds
            );

            IElement groupCard = cut.Find($"[data-testid='active-job-group-{b1.Id}']");
            Assert.Contains("×4", cut.Find($"[data-testid='job-group-count-{b1.Id}']").TextContent);
            Assert.Contains("Berserk", groupCard.QuerySelector(".tq-job-manga-title")!.TextContent);

            string summaryText = cut.Find($"[data-testid='job-group-summary-{b1.Id}']").TextContent;
            Assert.Contains("Ch 1.cbz, Ch 2.cbz", summaryText);
            Assert.Contains("+2 more", summaryText);
        });
    }

    [Fact]
    public async Task ProcessingSection_StaysUngrouped_ForSameMangaAndKind()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await using TestFixture fixture = await CreateFixtureAsync(
            db => SeedMangaAndChapters(db, (10, "Monster", [(101, "Ch 1.cbz"), (102, "Ch 2.cbz")])),
            ct
        );

        TaskJob j1 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            101,
            1,
            friendlyEntryName: "Ch 1.cbz",
            cancellationToken: ct
        );
        TaskJob j2 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            102,
            1,
            friendlyEntryName: "Ch 2.cbz",
            cancellationToken: ct
        );
        await SetJobAndFirstStepStatusAsync(
            fixture,
            j1.Id,
            TaskJobStatus.Processing,
            PersistedTaskStatus.Processing,
            workerId: "gpu-0",
            ct
        );
        await SetJobAndFirstStepStatusAsync(
            fixture,
            j2.Id,
            TaskJobStatus.Processing,
            PersistedTaskStatus.Processing,
            workerId: "gpu-1",
            ct
        );

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            IElement processingSection = cut.Find("[data-testid='section-processing']");
            Assert.Empty(processingSection.QuerySelectorAll("[data-testid^='active-job-group-']"));

            List<string> cardTestIds = processingSection
                .QuerySelectorAll("[data-testid^='active-job-card-']")
                .Select(el => el.GetAttribute("data-testid")!)
                .ToList();
            Assert.Equal([$"active-job-card-{j1.Id}", $"active-job-card-{j2.Id}"], cardTestIds);
            Assert.Contains(
                "Ch 1.cbz",
                cut.Find($"[data-testid='active-job-card-{j1.Id}']").TextContent
            );
            Assert.Contains(
                "Ch 2.cbz",
                cut.Find($"[data-testid='active-job-card-{j2.Id}']").TextContent
            );
        });
    }

    [Fact]
    public async Task SameMangaDifferentKinds_DoNotMergeIntoGroupCard()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await using TestFixture fixture = await CreateFixtureAsync(
            db =>
                SeedMangaAndChapters(db, (10, "Claymore", [(101, "Ch 1.cbz"), (102, "Ch 2.cbz")])),
            ct
        );

        TaskJob upscaleJob = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            101,
            1,
            friendlyEntryName: "Ch 1.cbz",
            cancellationToken: ct
        );
        TaskJob repairJob = await fixture.Scheduler.EnqueueRepairJobAsync(
            102,
            1,
            friendlyEntryName: "Ch 2.cbz",
            cancellationToken: ct
        );

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            IElement pendingSection = cut.Find("[data-testid='section-pending']");
            Assert.Empty(pendingSection.QuerySelectorAll("[data-testid^='active-job-group-']"));
            Assert.NotNull(cut.Find($"[data-testid='active-job-card-{upscaleJob.Id}']"));
            Assert.NotNull(cut.Find($"[data-testid='active-job-card-{repairJob.Id}']"));
        });
    }

    [Fact]
    public async Task ExpandedGroupCard_ShowsPerChapterActions_AndGroupCancelCancelsAllJobs()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await using TestFixture fixture = await CreateFixtureAsync(
            db =>
                SeedMangaAndChapters(
                    db,
                    (10, "Vinland Saga", [(101, "Ch 1.cbz"), (102, "Ch 2.cbz"), (103, "Ch 3.cbz")])
                ),
            ct
        );

        TaskJob j1 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            101,
            1,
            friendlyEntryName: "Ch 1.cbz",
            cancellationToken: ct
        );
        TaskJob j2 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            102,
            1,
            friendlyEntryName: "Ch 2.cbz",
            cancellationToken: ct
        );
        TaskJob j3 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            103,
            1,
            friendlyEntryName: "Ch 3.cbz",
            cancellationToken: ct
        );

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            IElement toggle = cut.Find($"[data-testid='toggle-job-group-{j1.Id}']");
            Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        });

        await cut.InvokeAsync(() => cut.Find($"[data-testid='toggle-job-group-{j1.Id}']").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(
                "true",
                cut.Find($"[data-testid='toggle-job-group-{j1.Id}']").GetAttribute("aria-expanded")
            );
            IElement drawer = cut.Find($"[data-testid='group-jobs-{j1.Id}']");
            foreach (
                var (job, file) in new[] { (j1, "Ch 1.cbz"), (j2, "Ch 2.cbz"), (j3, "Ch 3.cbz") }
            )
            {
                IElement row = drawer.QuerySelector($"[data-testid='group-item-{job.Id}']")!;
                Assert.NotNull(row);
                Assert.Contains($"#{job.Id}", row.TextContent);
                Assert.Contains(file, row.TextContent);
                Assert.NotNull(row.QuerySelector($"[data-testid='run-now-job-{job.Id}']"));
                Assert.NotNull(row.QuerySelector($"[data-testid='cancel-job-{job.Id}']"));
            }
        });

        // Canceling one chapter row leaves the remaining two jobs grouped.
        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-job-{j2.Id}']").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll($"[data-testid='group-item-{j2.Id}']"));
            Assert.Contains("×2", cut.Find($"[data-testid='job-group-count-{j1.Id}']").TextContent);
        });

        // Group-level cancel cancels every remaining job in the group.
        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-group-{j1.Id}']").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll($"[data-testid='active-job-group-{j1.Id}']"));
            Assert.Empty(cut.FindAll($"[data-testid='active-job-card-{j1.Id}']"));
            Assert.Empty(cut.FindAll($"[data-testid='active-job-card-{j3.Id}']"));
        });
    }

    [Fact]
    public async Task FailedSection_GroupsAdjacentSameMangaAndKind_AndShowsGroupRetry()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await using TestFixture fixture = await CreateFixtureAsync(
            db => SeedMangaAndChapters(db, (10, "Akira", [(101, "Vol 1.cbz"), (102, "Vol 2.cbz")])),
            ct
        );

        TaskJob j1 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            101,
            1,
            friendlyEntryName: "Vol 1.cbz",
            cancellationToken: ct
        );
        TaskJob j2 = await fixture.Scheduler.EnqueueUpscaleJobAsync(
            102,
            1,
            friendlyEntryName: "Vol 2.cbz",
            cancellationToken: ct
        );
        // Active jobs with a failed step stay in _activeJobs (Pending status) and render in Failed / Canceled.
        await SetJobAndFirstStepStatusAsync(
            fixture,
            j1.Id,
            TaskJobStatus.Pending,
            PersistedTaskStatus.Failed,
            workerId: null,
            ct
        );
        await SetJobAndFirstStepStatusAsync(
            fixture,
            j2.Id,
            TaskJobStatus.Pending,
            PersistedTaskStatus.Failed,
            workerId: null,
            ct
        );

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            IElement failedSection = cut.Find("[data-testid='section-failed']");
            Assert.NotNull(
                failedSection.QuerySelector($"[data-testid='active-job-group-{j1.Id}']")
            );
            Assert.Contains("×2", cut.Find($"[data-testid='job-group-count-{j1.Id}']").TextContent);
            Assert.NotNull(cut.Find($"[data-testid='retry-group-{j1.Id}']"));
            Assert.Contains(
                "Vol 1.cbz, Vol 2.cbz",
                cut.Find($"[data-testid='job-group-summary-{j1.Id}']").TextContent
            );
        });
    }

    [Fact]
    public async Task HeadJobLeavingExpandedGroup_KeepsRemainingGroupExpanded_AndPrunesWhenShrunkToOne()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await using TestFixture fixture = await CreateFixtureAsync(
            db =>
                SeedMangaAndChapters(
                    db,
                    (
                        10,
                        "Planetes",
                        [(101, "Ch 1.cbz"), (102, "Ch 2.cbz"), (103, "Ch 3.cbz"), (104, "Ch 4.cbz")]
                    )
                ),
            ct
        );

        TaskJob j1 = await fixture.Scheduler.EnqueueUpscaleJobAsync(101, 1, cancellationToken: ct);
        TaskJob j2 = await fixture.Scheduler.EnqueueUpscaleJobAsync(102, 1, cancellationToken: ct);
        TaskJob j3 = await fixture.Scheduler.EnqueueUpscaleJobAsync(103, 1, cancellationToken: ct);

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find($"[data-testid='toggle-job-group-{j1.Id}']"));
        });

        await cut.InvokeAsync(() => cut.Find($"[data-testid='toggle-job-group-{j1.Id}']").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find($"[data-testid='group-jobs-{j1.Id}']"));
        });

        // Removing the head job shifts FirstJobId from j1 to j2, yet the group stays expanded.
        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-job-{j1.Id}']").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(
                "true",
                cut.Find($"[data-testid='toggle-job-group-{j2.Id}']").GetAttribute("aria-expanded")
            );
            IElement drawer = cut.Find($"[data-testid='group-jobs-{j2.Id}']");
            Assert.NotNull(drawer.QuerySelector($"[data-testid='group-item-{j2.Id}']"));
            Assert.NotNull(drawer.QuerySelector($"[data-testid='group-item-{j3.Id}']"));
        });

        // Shrinking to a single job prunes the expanded state so a later re-group starts collapsed.
        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-job-{j2.Id}']").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll($"[data-testid='active-job-group-{j3.Id}']"));
            Assert.NotNull(cut.Find($"[data-testid='active-job-card-{j3.Id}']"));
        });

        await fixture.Scheduler.EnqueueUpscaleJobAsync(104, 1, cancellationToken: ct);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(
                "false",
                cut.Find($"[data-testid='toggle-job-group-{j3.Id}']").GetAttribute("aria-expanded")
            );
            Assert.Empty(cut.FindAll($"[data-testid='group-jobs-{j3.Id}']"));
        });
    }

    [Fact]
    public async Task GroupCheckbox_SupportsUncheckedIndeterminateCheckedUnchecked()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await using TestFixture fixture = await CreateFixtureAsync(
            db => SeedMangaAndChapters(db, (10, "Pluto", [(101, "Ch 1.cbz"), (102, "Ch 2.cbz")])),
            ct
        );

        TaskJob j1 = await fixture.Scheduler.EnqueueUpscaleJobAsync(101, 1, cancellationToken: ct);

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find($"[data-testid='select-job-{j1.Id}']"));
        });

        // Select the single job before a second adjacent job forms a group -> indeterminate state.
        await cut.InvokeAsync(() => cut.Find($"[data-testid='select-job-{j1.Id}']").Change(true));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("1 selected", cut.Find("[data-testid='bulk-action-bar']").TextContent);
        });

        await fixture.Scheduler.EnqueueUpscaleJobAsync(102, 1, cancellationToken: ct);

        cut.WaitForAssertion(() =>
        {
            IElement groupCheck = cut.Find($"[data-testid='select-job-group-{j1.Id}']");
            IElement input = groupCheck.TagName.Equals("INPUT", StringComparison.OrdinalIgnoreCase)
                ? groupCheck
                : groupCheck.QuerySelector("input")!;
            Assert.Equal("mixed", input.GetAttribute("aria-checked"));
            Assert.Contains("1 selected", cut.Find("[data-testid='bulk-action-bar']").TextContent);
        });

        // Indeterminate -> Checked (selects both jobs in the group).
        await cut.InvokeAsync(() =>
            cut.Find($"[data-testid='select-job-group-{j1.Id}']").Change(true)
        );
        cut.WaitForAssertion(() =>
        {
            IElement groupCheck = cut.Find($"[data-testid='select-job-group-{j1.Id}']");
            IElement input = groupCheck.TagName.Equals("INPUT", StringComparison.OrdinalIgnoreCase)
                ? groupCheck
                : groupCheck.QuerySelector("input")!;
            Assert.Equal("true", input.GetAttribute("aria-checked"));
            Assert.Contains("2 selected", cut.Find("[data-testid='bulk-action-bar']").TextContent);
        });

        // Checked -> Unchecked (deselects both jobs in the group).
        await cut.InvokeAsync(() =>
            cut.Find($"[data-testid='select-job-group-{j1.Id}']").Change(false)
        );
        cut.WaitForAssertion(() =>
        {
            IElement groupCheck = cut.Find($"[data-testid='select-job-group-{j1.Id}']");
            IElement input = groupCheck.TagName.Equals("INPUT", StringComparison.OrdinalIgnoreCase)
                ? groupCheck
                : groupCheck.QuerySelector("input")!;
            Assert.Equal("false", input.GetAttribute("aria-checked"));
            Assert.Empty(cut.FindAll("[data-testid='bulk-action-bar']"));
        });
    }

    [Fact]
    public async Task GroupRetryAll_WhenOneStepThrows_ShowsErrorAndReportsOnlySucceededCount()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        ISnackbar snackbar = Substitute.For<ISnackbar>();
        ITaskLockService taskLockService = Substitute.For<ITaskLockService>();
        bool failOnRetry = false;
        taskLockService
            .EnsureCanEnqueueAsync(Arg.Any<BaseTask>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                if (failOnRetry && ci[0] is IChapterTask ch && ch.ChapterId == 102)
                {
                    return Task.FromException(new TimeoutException("retry failed"));
                }

                return Task.CompletedTask;
            });

        await using TestFixture fixture = await CreateFixtureAsync(
            db =>
                SeedMangaAndChapters(
                    db,
                    (10, "Dorohedoro", [(101, "Ch 1.cbz"), (102, "Ch 2.cbz")])
                ),
            ct,
            snackbar: snackbar,
            taskLockService: taskLockService
        );

        TaskJob j1 = await fixture.Scheduler.EnqueueUpscaleJobAsync(101, 1, cancellationToken: ct);
        TaskJob j2 = await fixture.Scheduler.EnqueueUpscaleJobAsync(102, 1, cancellationToken: ct);
        await SetJobAndFirstStepStatusAsync(
            fixture,
            j1.Id,
            TaskJobStatus.Pending,
            PersistedTaskStatus.Failed,
            workerId: null,
            ct
        );
        await SetJobAndFirstStepStatusAsync(
            fixture,
            j2.Id,
            TaskJobStatus.Pending,
            PersistedTaskStatus.Failed,
            workerId: null,
            ct
        );

        Render<MudPopoverProvider>();
        IRenderedComponent<TaskQueues> cut = Render<TaskQueues>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find($"[data-testid='retry-group-{j1.Id}']"));
        });

        failOnRetry = true;
        await cut.InvokeAsync(() => cut.Find($"[data-testid='retry-group-{j1.Id}']").Click());

        cut.WaitForAssertion(() =>
        {
            snackbar.Received(1).Add("Queued retry for 1 step(s).", Severity.Info);
            snackbar.Received(1).Add("Failed to retry 1 step(s): retry failed", Severity.Error);
            snackbar.DidNotReceive().Add("Queued retry for 2 step(s).", Arg.Any<Severity>());
        });
    }
}
