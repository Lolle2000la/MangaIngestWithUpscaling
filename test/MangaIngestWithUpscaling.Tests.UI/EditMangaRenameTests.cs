using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Components.MangaManagement.Chapters;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class EditMangaRenameTests : BunitContext
{
    private TestDatabaseHelper.TestDbContext _testDb = null!;
    private ApplicationDbContext _dbContext = null!;
    private IMangaMetadataChanger _metadataChanger = null!;
    private ISnackbar _snackbar = null!;
    private IMetadataHandlingService _metadataHandler = null!;
    private IChapterDeletion _chapterDeletion = null!;
    private ITaskQueue _taskQueue = null!;
    private IDialogService _dialogService = null!;
    private IFileSystem _fileSystem = null!;
    private IChapterChangedNotifier _chapterChangedNotifier = null!;
    private IChapterMergeRevertService _chapterMergeRevertService = null!;
    private IChapterMergeCoordinator _chapterMergeCoordinator = null!;
    private IWebHostEnvironment _webHostEnvironment = null!;
    private ILibraryIntegrityChecker _libraryIntegrityChecker = null!;
    private ISplitProcessingService _splitProcessingService = null!;
    private ISplitProcessingCoordinator _splitProcessingCoordinator = null!;
    private ISplitProcessingStateManager _splitStateManager = null!;
    private IManualSplitService _manualSplitService = null!;

    // Real (unstarted) registry: nothing flushes until a test pushes a task through the
    // registry's change hooks, so lock transitions are deterministic.
    private TaskRegistry _taskRegistry = null!;

    public EditMangaRenameTests()
    {
        _metadataChanger = Substitute.For<IMangaMetadataChanger>();
        _snackbar = Substitute.For<ISnackbar>();
        _metadataHandler = Substitute.For<IMetadataHandlingService>();
        _chapterDeletion = Substitute.For<IChapterDeletion>();
        _taskQueue = Substitute.For<ITaskQueue>();
        _dialogService = Substitute.For<IDialogService>();
        _fileSystem = Substitute.For<IFileSystem>();
        _chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        _chapterMergeRevertService = Substitute.For<IChapterMergeRevertService>();
        _chapterMergeCoordinator = Substitute.For<IChapterMergeCoordinator>();
        _webHostEnvironment = Substitute.For<IWebHostEnvironment>();
        _webHostEnvironment.EnvironmentName.Returns("Test");
        _libraryIntegrityChecker = Substitute.For<ILibraryIntegrityChecker>();
        _splitProcessingService = Substitute.For<ISplitProcessingService>();
        _splitProcessingCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        _splitStateManager = Substitute.For<ISplitProcessingStateManager>();
        _manualSplitService = Substitute.For<IManualSplitService>();
        _taskRegistry = TaskQueueUiTestSupport.CreateUnstartedRegistry();

        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<ILogger<EditManga>>(Substitute.For<ILogger<EditManga>>());
        Services.AddSingleton<ILogger<ChapterList>>(Substitute.For<ILogger<ChapterList>>());
        Services.AddSingleton(_dbContext);
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new TestContextFactory(() => _testDb.CreateContext())
        );
        Services.AddSingleton(_metadataChanger);
        Services.AddSingleton(_snackbar);
        Services.AddSingleton(_metadataHandler);
        Services.AddSingleton(_chapterDeletion);
        Services.AddSingleton(_taskQueue);
        Services.AddSingleton(_taskRegistry);
        Services.AddSingleton(TaskQueueUiTestSupport.CreateSchedulerSubstitute());
        Services.AddSingleton(_dialogService);
        Services.AddSingleton(_fileSystem);
        Services.AddSingleton(_chapterChangedNotifier);
        Services.AddSingleton(_chapterMergeRevertService);
        Services.AddSingleton(_chapterMergeCoordinator);
        Services.AddSingleton(_webHostEnvironment);
        Services.AddSingleton(_libraryIntegrityChecker);
        Services.AddSingleton(_splitProcessingService);
        Services.AddSingleton(_splitProcessingCoordinator);
        Services.AddSingleton(_splitStateManager);
        Services.AddSingleton(_manualSplitService);
        Services.AddSingleton(new CircuitDbContextGate());

        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("mudPopover.initialize").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.connect").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.updatekey").SetVoidResult();
        JSInterop.SetupVoid("mudScrollManager.lockScroll").SetVoidResult();
        JSInterop.SetupVoid("mudScrollListener.listenForScroll").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.addOnBlurEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.removeOnBlurEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.addOnFocusEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.removeOnFocusEvent").SetVoidResult();
    }

    private async Task SeedMangaAsync(string title = "Old Title")
    {
        var library = new Library
        {
            Id = 1,
            Name = "Test Library",
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        var manga = new Manga
        {
            Id = 1,
            PrimaryTitle = title,
            Library = library,
            LibraryId = library.Id,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SeedChapterAsync()
    {
        Manga manga = await _dbContext
            .MangaSeries.Include(m => m.Chapters)
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        _dbContext.Chapters.Add(
            new Chapter
            {
                Id = 1,
                FileName = "Chapter 1.cbz",
                RelativePath = "Old Title/Chapter 1.cbz",
                Manga = manga,
                MangaId = manga.Id,
                IsUpscaled = false,
            }
        );
        await _dbContext.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// Pushes a pending rename task locking manga 1 into the registry and flushes it, so the
    /// page observes it as a live resource lock. Nothing else notifies the registry, so every
    /// lock transition in a test comes from an explicit call here.
    /// </summary>
    private async Task<PersistedTask> QueueMangaLockAsync(
        int taskId = 42,
        PersistedTaskStatus status = PersistedTaskStatus.Pending
    )
    {
        PersistedTask task = new()
        {
            Id = taskId,
            Data = new RenameMangaTask(1, "New Title", true, $"operation-{taskId}"),
            Status = status,
            Order = 1,
            CreatedAt = DateTime.UtcNow,
        };
        await TaskQueueUiTestSupport.NotifyTaskChangedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);
        return task;
    }

    /// <summary>Removes a task from the registry view, like a completed/cancelled task does.</summary>
    private async Task ReleaseMangaLockAsync(PersistedTask task)
    {
        await TaskQueueUiTestSupport.NotifyTaskRemovedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);
    }

    /// <summary>
    /// Commits changes through a dedicated context, like a background rename task writes the
    /// row it processes, so the component-scoped context can be reconciled against the
    /// persisted state without racing it.
    /// </summary>
    private async Task CommitThroughBackendAsync(Func<ApplicationDbContext, Task> commit)
    {
        await Task.Run(async () =>
        {
            await using ApplicationDbContext backendContext = _testDb.CreateContext();
            await commit(backendContext).ConfigureAwait(false);
        });
    }

    private IRenderedComponent<EditManga> RenderEditManga()
    {
        RenderFragment popover = builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
        };
        Render(popover);
        return Render<EditManga>(parameters => parameters.Add(p => p.MangaId, 1));
    }

    private static async Task TriggerSaveAsync(
        IRenderedComponent<EditManga> component,
        string newTitle
    )
    {
        component.WaitForAssertion(
            () => Assert.NotEmpty(component.FindComponents<MudTextField<string>>()),
            TimeSpan.FromSeconds(10)
        );

        IRenderedComponent<MudTextField<string>> titleField = component
            .FindComponents<MudTextField<string>>()
            .First();
        await component.InvokeAsync(() => titleField.Instance.ValueChanged.InvokeAsync(newTitle));

        await InvokeSaveAsync(component);
    }

    private static async Task InvokeSaveAsync(IRenderedComponent<EditManga> component)
    {
        IRenderedComponent<MudButton> saveButton = component
            .FindComponents<MudButton>()
            .First(b => b.Markup.Contains("Save Changes"));
        // Invoke the click callback directly (the button is disabled until the form is touched and
        // valid) without awaiting the handler: Save blocks on the fake changer.
        await component.InvokeAsync(() =>
        {
            _ = saveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
    }

    private static async Task InvokeSaveAndAwaitAsync(IRenderedComponent<EditManga> component)
    {
        IRenderedComponent<MudButton> saveButton = component
            .FindComponents<MudButton>()
            .First(b => b.Markup.Contains("Save Changes"));
        await component.InvokeAsync(() =>
            saveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );
    }

    private static IElement? FindEnabledCancelButton(IRenderedComponent<EditManga> component) =>
        component
            .FindAll("button.rename-cancel-button")
            .FirstOrDefault(b =>
                !b.HasAttribute("disabled") && !b.ClassList.Contains("mud-disabled")
            );

    /// <summary>
    ///     Clicks the enabled rename-cancel button. The lookup runs inside the dispatcher,
    ///     synchronously with the click: under a slow provider (Npgsql) the page re-renders
    ///     between a separate lookup and the click, which invalidates the captured element's
    ///     event handler id.
    /// </summary>
    private static Task ClickEnabledCancelButtonAsync(IRenderedComponent<EditManga> component) =>
        component.InvokeAsync(async () =>
        {
            IElement? cancelButton = FindEnabledCancelButton(component);
            Assert.NotNull(cancelButton);
            await cancelButton!.ClickAsync(new MouseEventArgs());
        });

    [Fact]
    public async Task EditManga_RenameSaveQueuesTaskDisablesControlsAndLockReportsProgress()
    {
        await SeedMangaAsync();

        var promptStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var promptRelease = new TaskCompletionSource<RenameResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                promptStarted.TrySetResult(true);
                return promptRelease.Task;
            });

        IRenderedComponent<EditManga> component = RenderEditManga();
        await TriggerSaveAsync(component, "New Title");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        // The save is in flight: the form is busy (controls disabled) and the queued-rename
        // warning explains that the title stays unchanged until the task finishes.
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains(
                    "disabled",
                    component.FindComponents<MudTextField<string>>().First().Markup
                );
                IElement saveButton = component
                    .FindAll("button")
                    .First(b => b.TextContent.Contains("Save Changes"));
                Assert.True(
                    saveButton.HasAttribute("disabled")
                        || saveButton.ClassList.Contains("mud-disabled")
                );
                Assert.Contains(
                    "Saving queues a background task that moves the files and updates the metadata. The title stays unchanged until that task finishes.",
                    component.Markup
                );
            },
            TimeSpan.FromSeconds(10)
        );

        promptRelease.TrySetResult(null);

        // The confirmed prompt queues the rename task: busy clears, the title field comes back
        // and the page stays on the details view (the rename runs in the background).
        component.WaitForAssertion(
            () =>
            {
                _snackbar
                    .Received(1)
                    .Add("Rename to \"New Title\" added to the task queue.", Severity.Info);
                Assert.DoesNotContain(
                    "disabled",
                    component.FindComponents<MudTextField<string>>().First().Markup
                );
            },
            TimeSpan.FromSeconds(10)
        );
        _ = _taskQueue.Received(1).EnqueueAsync(Arg.Any<RenameMangaTask>());
        _ = _metadataChanger
            .DidNotReceive()
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            );

        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        Assert.DoesNotContain("/mangas", navigation.Uri);

        // The queued task locks the manga: the lock indicator appears and its progress bar
        // tracks the task's progress.
        RenameMangaTask taskData = new(1, "New Title", true, "operation-progress");
        taskData.Progress.Current = 2;
        taskData.Progress.Total = 4;
        PersistedTask task = new()
        {
            Id = 42,
            Data = taskData,
            Status = PersistedTaskStatus.Processing,
            Order = 1,
            CreatedAt = DateTime.UtcNow,
        };
        await TaskQueueUiTestSupport.NotifyTaskChangedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);

        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("A background task is modifying this manga.", component.Markup);
                Assert.NotEmpty(component.FindComponents<MudProgressLinear>());
            },
            TimeSpan.FromSeconds(10)
        );

        // The task completes and leaves the queue: the indicator disappears and the persisted
        // state reloads.
        await ReleaseMangaLockAsync(task);
        component.WaitForAssertion(
            () =>
            {
                Assert.DoesNotContain(
                    "A background task is modifying this manga.",
                    component.Markup
                );
                Assert.Empty(component.FindComponents<MudProgressLinear>());
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task EditManga_PendingRenameCancelRequestsQueueCancellationAndWarnsWhenNotPending()
    {
        await SeedMangaAsync();

        const int TaskId = 42;
        await QueueMangaLockAsync(TaskId);
        _taskQueue
            .TryCancelPendingAsync(TaskId)
            .Returns(Task.FromResult(PendingCancelOutcome.NotPending));

        IRenderedComponent<EditManga> component = RenderEditManga();
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("A background task is modifying this manga.", component.Markup);
                Assert.NotNull(FindEnabledCancelButton(component));
            },
            TimeSpan.FromSeconds(10)
        );

        await ClickEnabledCancelButtonAsync(component);

        // Cancelling the queued task asks the queue to pull the pending task; a refused
        // cancellation warns instead of failing with an error, and the manga stays locked
        // because the task is still pending in the registry view.
        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(TaskId);
                _snackbar
                    .Received(1)
                    .Add(
                        "The task is no longer pending; it may have started or already finished. The manga stays locked until it completes.",
                        Severity.Warning
                    );
                Assert.Contains("A background task is modifying this manga.", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task EditManga_ReloadAfterRenameTaskCommitShowsPersistedTitleAndSecondSaveDoesNotRequeue()
    {
        await SeedMangaAsync();

        RenameMangaTask? queuedTask = null;
        _taskQueue
            .EnqueueAsync(Arg.Any<RenameMangaTask>())
            .Returns(call =>
            {
                queuedTask = call.Arg<RenameMangaTask>();
                return Task.CompletedTask;
            });

        IRenderedComponent<EditManga> component = RenderEditManga();
        await TriggerSaveAsync(component, "New Title");

        component.WaitForAssertion(
            () =>
            {
                _snackbar
                    .Received(1)
                    .Add("Rename to \"New Title\" added to the task queue.", Severity.Info);
                Assert.NotNull(queuedTask);
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.Equal(1, queuedTask!.MangaId);
        Assert.Equal("New Title", queuedTask.TargetTitle);

        // The rename runs as a background task: the page stays on the details view and the
        // drafts reload from the persisted state, so the title field shows the old title.
        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        Assert.DoesNotContain("/mangas", navigation.Uri);
        component.WaitForAssertion(
            () =>
                Assert.Contains(
                    "Old Title",
                    component.FindComponents<MudTextField<string>>().First().Markup
                ),
            TimeSpan.FromSeconds(10)
        );

        // The queued task commits the new title through its own context while the page is
        // open, then completes and leaves the queue.
        await CommitThroughBackendAsync(async backendContext =>
        {
            Manga persistedManga = await backendContext
                .MangaSeries.Include(m => m.OtherTitles)
                .SingleAsync(m => m.Id == 1, CancellationToken.None)
                .ConfigureAwait(false);
            persistedManga.ChangePrimaryTitle("New Title", true);
            await backendContext.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        });
        PersistedTask task = await QueueMangaLockAsync();
        await ReleaseMangaLockAsync(task);

        // The lock release reloads the persisted row: the form and the header show the
        // committed title, not the pre-task one.
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains(
                    "New Title",
                    component.FindComponents<MudTextField<string>>().First().Markup
                );
                Assert.Contains("New Title", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );

        // Saving again without editing the title must not queue a second rename: the
        // reloaded drafts match the persisted title, so the save takes the no-title-change
        // path and reports success.
        await InvokeSaveAndAwaitAsync(component);
        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Manga updated successfully.", Severity.Success);
            },
            TimeSpan.FromSeconds(10)
        );
        _ = _taskQueue.Received(1).EnqueueAsync(Arg.Any<RenameMangaTask>());
        Assert.EndsWith("/mangas", navigation.Uri);

        await using ApplicationDbContext verifyContext = _testDb.CreateContext();
        Manga persisted = await verifyContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("New Title", persisted.PrimaryTitle);
        Assert.Contains(persisted.OtherTitles, title => title.Title == "Old Title");
    }

    [Fact]
    public async Task EditManga_ReloadAfterRenameCommitReloadsCommittedChapterPathsWithoutStaleChanges()
    {
        await SeedMangaAsync();
        await SeedChapterAsync();

        // Pin the component's own detach contract instead of EF's incidental behaviour: with the
        // default Immediate cascade timing, detaching the manga already removes the tracked
        // chapters from the change tracker, so the test would pass even if EditManga stopped
        // detaching them explicitly. Never makes the explicit chapter detach load-bearing.
        _dbContext.ChangeTracker.CascadeDeleteTiming = CascadeTiming.Never;

        IRenderedComponent<EditManga> component = RenderEditManga();
        await TriggerSaveAsync(component, "New Title");

        component.WaitForAssertion(
            () =>
                _snackbar
                    .Received(1)
                    .Add("Rename to \"New Title\" added to the task queue.", Severity.Info),
            TimeSpan.FromSeconds(10)
        );

        // The rename task commits the title and the chapter paths through its own context
        // while the page is open, then completes and leaves the queue.
        await CommitThroughBackendAsync(async backendContext =>
        {
            Manga persistedManga = await backendContext
                .MangaSeries.Include(m => m.OtherTitles)
                .SingleAsync(m => m.Id == 1, CancellationToken.None)
                .ConfigureAwait(false);
            persistedManga.ChangePrimaryTitle("New Title", true);

            Chapter persistedChapter = await backendContext
                .Chapters.SingleAsync(c => c.Id == 1, CancellationToken.None)
                .ConfigureAwait(false);
            persistedChapter.RelativePath = "New Title/Chapter 1.cbz";
            await backendContext.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        });
        PersistedTask task = await QueueMangaLockAsync();
        await ReleaseMangaLockAsync(task);

        component.WaitForAssertion(
            () =>
            {
                // The reloaded page shows the committed title, not the pre-rename one.
                Assert.Contains(
                    "New Title",
                    component.FindComponents<MudTextField<string>>().First().Markup
                );
                // The reloaded chapter carries the committed path, and no stale modification
                // may remain pending on the component context: a later save must not write
                // stale paths over the committed ones.
                Chapter trackedChapterAfterReload = _dbContext.Chapters.Local.Single(c =>
                    c.Id == 1
                );
                Assert.Equal("New Title/Chapter 1.cbz", trackedChapterAfterReload.RelativePath);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task EditManga_EmbeddedChapterListMutationActionsDisabledButUpscaleEnabledWhileQueuedRenameTaskLocksManga()
    {
        await SeedMangaAsync();
        await SeedChapterAsync();
        _metadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Test Chapter", "1")));
        _chapterMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _chapterMergeRevertService
            .CanRevertChapterAsync(Arg.Any<Chapter>(), Arg.Any<CancellationToken>())
            .Returns(false);

        IRenderedComponent<EditManga> component = RenderEditManga();
        await TriggerSaveAsync(component, "New Title");

        component.WaitForAssertion(
            () =>
                _snackbar
                    .Received(1)
                    .Add("Rename to \"New Title\" added to the task queue.", Severity.Info),
            TimeSpan.FromSeconds(10)
        );

        // The queued rename task holds the manga's resource lock: the embedded ChapterList
        // mounts in its disabled (mutation-gated) state while the lock is active, with the
        // upscale enqueue control still enabled.
        PersistedTask task = await QueueMangaLockAsync(status: PersistedTaskStatus.Processing);

        await component.InvokeAsync(() =>
            component
                .FindAll(".mud-tab")
                .First(tab => tab.TextContent.Contains("Chapters"))
                .ClickAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () => Assert.NotEmpty(component.FindComponents<ChapterList>()),
            TimeSpan.FromSeconds(10)
        );
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("tr"), row =>
                    row.QuerySelectorAll("td").Any() && row.TextContent.Contains("Chapter 1.cbz")
                ),
            TimeSpan.FromSeconds(10)
        );

        IElement chapterRow = component
            .FindAll("tr")
            .First(row =>
                row.QuerySelectorAll("td").Any() && row.TextContent.Contains("Chapter 1.cbz")
            );
        IReadOnlyList<IElement> rowButtons = chapterRow.QuerySelectorAll("button").ToList();
        Assert.NotEmpty(rowButtons);

        // A queued rename lock maps to Disabled=true, UpscaleDisabled=false: the mutation
        // actions are gated, but the upscale enqueue control stays enabled (only a delete lock
        // or a caller save sets UpscaleDisabled).
        IElement upscaleButton = chapterRow.QuerySelectorAll("button[title='Upscale']").Single();
        Assert.False(
            upscaleButton.HasAttribute("disabled")
                || upscaleButton.ClassList.Contains("mud-disabled"),
            "Embedded ChapterList upscale control must stay enabled while a queued rename task locks the manga"
        );
        Assert.All(rowButtons.Where(button => button.GetAttribute("title") != "Upscale"), button =>
            Assert.True(
                button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled"),
                "Embedded ChapterList mutation actions must be disabled while a queued rename task locks the manga"
            )
        );

        int inputsBefore = component.FindComponents<MudInput<string>>().Count;
        await component.InvokeAsync(() =>
            component
                .FindAll("tr")
                .First(row =>
                    row.QuerySelectorAll("td").Any() && row.TextContent.Contains("Chapter 1.cbz")
                )
                .ClickAsync(new MouseEventArgs())
        );
        Assert.Equal(inputsBefore, component.FindComponents<MudInput<string>>().Count);

        // The task completes and leaves the queue: the lock releases.
        await ReleaseMangaLockAsync(task);
        component.WaitForAssertion(
            () =>
                Assert.DoesNotContain(
                    "A background task is modifying this manga.",
                    component.Markup
                ),
            TimeSpan.FromSeconds(10)
        );

        // The embedded ChapterList transitions from its disabled snapshot to its tracked state
        // when the lock releases; wait for that reload and the integrity check it starts so
        // neither outlives the renderer/context teardown (which would hang PostgreSQL UI teardown).
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        IRenderedComponent<ChapterList> chapterList = component.FindComponent<ChapterList>();
        await chapterList
            .Instance.WaitForPendingOperationsAsync(ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);
        // Wait until the transition has started the integrity check the disabled mount skipped,
        // then wait for that generation: it may be scheduled just after the reload completes.
        component.WaitForAssertion(
            () =>
                _libraryIntegrityChecker
                    .Received(1)
                    .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>()),
            TimeSpan.FromSeconds(10)
        );
        await chapterList
            .Instance.WaitForIntegrityGenerationsAsync(ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);

        if (_testDb is not null)
        {
            TestDatabaseHelper.TestDbContext testDb = _testDb;
            _testDb = null!;
            await testDb.DisposeAsync().ConfigureAwait(false);
        }
    }
}
