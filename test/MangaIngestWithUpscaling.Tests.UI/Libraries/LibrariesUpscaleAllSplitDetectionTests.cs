using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using LibrariesPage = MangaIngestWithUpscaling.Components.Libraries.Libraries;

namespace MangaIngestWithUpscaling.Tests.UI.Libraries;

public class LibrariesUpscaleAllSplitDetectionTests : BunitContext
{
    private readonly TestDatabase _database;
    private readonly ISplitProcessingCoordinator _splitCoordinator;
    private readonly UnifiedTaskScheduler _scheduler;
    private readonly ServiceProvider _schedulerProvider;

    public LibrariesUpscaleAllSplitDetectionTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }

        var factory = new TestDbContextFactory(_database);
        var schedulerServices = new ServiceCollection();
        schedulerServices.AddDbContext<ApplicationDbContext>(options =>
            _database.Configure(options)
        );
        _schedulerProvider = schedulerServices.BuildServiceProvider();

        _scheduler = new UnifiedTaskScheduler(
            _schedulerProvider.GetRequiredService<IServiceScopeFactory>(),
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0L, () => long.MaxValue),
            NullLogger<UnifiedTaskScheduler>.Instance
        );
        _splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(factory);
        Services.AddSingleton(Substitute.For<IDialogService>());
        Services.AddSingleton(Substitute.For<ISnackbar>());
        Services.AddSingleton<ILogger<LibrariesPage>>(NullLogger<LibrariesPage>.Instance);
        Services.AddSingleton(_scheduler);
        Services.AddSingleton(
            MangaIngestWithUpscaling.Tests.UI.Helpers.TaskQueueUiTestSupport.CreateQueueSubstitute(
                _scheduler
            )
        );
        Services.AddSingleton(_splitCoordinator);

        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("mudPopover.initialize").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.connect").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.updatekey").SetVoidResult();
        JSInterop.SetupVoid("mudScrollManager.lockScroll").SetVoidResult();
        JSInterop.SetupVoid("mudScrollListener.listenForScroll").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.focusFirst").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.focusLast").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.saveFocus").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.restoreFocus").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.addOnBlurEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.removeOnBlurEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.addOnFocusEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.removeOnFocusEvent").SetVoidResult();
        JSInterop.Setup<bool>("mudElementRef.focusFirst").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.focusLast").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.saveFocus").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.restoreFocus").SetResult(true);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _scheduler.Dispose();
        await _schedulerProvider.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsyncCore().ConfigureAwait(false);
        await _database.DisposeAsync().ConfigureAwait(false);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task OnUpscaleAll_SchedulesSplitDetectionWhenNeeded_SkipsActiveAndUnapplied_AndUpscalesReadyChapters()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        int chNeedsSplit;
        int chReady;
        int chAlreadyQueued;
        int chUnapplied;

        await using (ApplicationDbContext ctx = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Default",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Webp,
                Quality = 80,
            };
            var library = new Library
            {
                Name = "Test Lib",
                NotUpscaledLibraryPath = "/tmp/orig",
                UpscaledLibraryPath = "/tmp/upscaled",
                UpscalerProfile = profile,
                StripDetectionMode = StripDetectionMode.DetectAndApply,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var c1 = new Chapter
            {
                FileName = "01.cbz",
                RelativePath = "Series/01.cbz",
                Manga = manga,
            };
            var c2 = new Chapter
            {
                FileName = "02.cbz",
                RelativePath = "Series/02.cbz",
                Manga = manga,
            };
            var c3 = new Chapter
            {
                FileName = "03.cbz",
                RelativePath = "Series/03.cbz",
                Manga = manga,
            };
            var c4 = new Chapter
            {
                FileName = "04.cbz",
                RelativePath = "Series/04.cbz",
                Manga = manga,
            };
            ctx.AddRange(profile, library, manga, c1, c2, c3, c4);
            await ctx.SaveChangesAsync(ct);

            chNeedsSplit = c1.Id;
            chReady = c2.Id;
            chAlreadyQueued = c3.Id;
            chUnapplied = c4.Id;

            ctx.PersistedTasks.Add(
                new PersistedTask
                {
                    Job = new TaskJob { Kind = "Upscale", Status = TaskJobStatus.Pending },
                    TaskType = nameof(UpscalePagesTask),
                    Data = new UpscalePagesTask(chAlreadyQueued, profile.Id),
                    Status = PersistedTaskStatus.Pending,
                    Order = 1,
                }
            );
            ctx.ChapterSplitProcessingStates.Add(
                new ChapterSplitProcessingState
                {
                    ChapterId = chUnapplied,
                    Status = SplitProcessingStatus.Detected,
                    LastProcessedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION,
                    LastAppliedDetectorVersion = 0,
                }
            );
            await ctx.SaveChangesAsync(ct);
        }

        _splitCoordinator
            .ShouldProcessAsync(
                chNeedsSplit,
                StripDetectionMode.DetectAndApply,
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        _splitCoordinator
            .ShouldProcessAsync(
                chReady,
                StripDetectionMode.DetectAndApply,
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(false);

        IRenderedComponent<LibrariesPage> cut = Render<LibrariesPage>();
        cut.WaitForAssertion(() => Assert.Contains("Test Lib", cut.Markup));

        var upscaleAllButton = cut.FindAll("button")
            .Single(b => b.TextContent.Contains("UpscaleAll", StringComparison.Ordinal));
        await cut.InvokeAsync(() => upscaleAllButton.ClickAsync());

        List<PersistedTask> tasks = [];
        cut.WaitForAssertion(
            () =>
            {
                using ApplicationDbContext verify = _database.CreateContext();
                tasks = verify.PersistedTasks.AsNoTracking().ToList();
                Assert.Contains(tasks, t =>
                    t.Data is DetectSplitCandidatesTask d && d.ChapterId == chNeedsSplit
                );
                Assert.Contains(tasks, t => t.Data is UpscalePagesTask u && u.ChapterId == chReady);
            },
            TimeSpan.FromSeconds(10)
        );

        Assert.Contains(tasks, t => t.Data is ApplySplitsTask a && a.ChapterId == chNeedsSplit);
        Assert.DoesNotContain(tasks, t =>
            t.Data is UpscalePagesTask u && u.ChapterId == chNeedsSplit
        );

        Assert.Single(tasks, t => t.Data is UpscalePagesTask u && u.ChapterId == chAlreadyQueued);
        Assert.DoesNotContain(tasks, t =>
            t.Data is UpscalePagesTask u && u.ChapterId == chUnapplied
        );
    }
}
