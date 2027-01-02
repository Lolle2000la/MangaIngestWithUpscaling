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
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

/// <summary>
/// The task-backed save flow of the <see cref="EditManga" /> page: a title edit saves the
/// non-title settings first, resolves the title collision, and enqueues a
/// <see cref="RenameMangaTask" /> instead of changing the title inline; the entity keeps the old
/// title, the page stays on the details view, and an externally appearing lock disables the form
/// live. Lock release reloads the persisted state (including a completed rename's new title, or a
/// completed delete's missing row), and every pending- and running-cancel outcome is handled.
/// </summary>
public class EditMangaTaskSaveTests : BunitContext
{
    private readonly BlockingQueryInterceptor _interceptor = new();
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
    // registry's change hooks, so every lock transition is deterministic.
    private TaskRegistry _taskRegistry = null!;

    public EditMangaTaskSaveTests()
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

        _testDb = TestDatabaseHelper.CreateDatabase(_interceptor);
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

    // ────────────────────────────── seeding ──────────────────────────────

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
    /// Commits changes through a dedicated context, like a background rename/delete task writes
    /// the row it processes, so the component-scoped context can be reconciled against the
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

    // ─────────────────────────── lock helpers ────────────────────────────

    /// <summary>
    /// Pushes a task locking manga 1 into the registry and flushes it, so the page observes it as
    /// a live resource lock. Nothing else notifies the registry, so every lock transition in a
    /// test comes from an explicit call here.
    /// </summary>
    private async Task<PersistedTask> QueueMangaLockAsync(
        BaseTask data,
        int taskId = 42,
        PersistedTaskStatus status = PersistedTaskStatus.Pending
    )
    {
        PersistedTask task = new()
        {
            Id = taskId,
            Data = data,
            Status = status,
            Order = 1,
            CreatedAt = DateTime.UtcNow,
        };
        await TaskQueueUiTestSupport.NotifyTaskChangedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);
        return task;
    }

    private Task<PersistedTask> QueuePendingRenameLockAsync(int taskId = 42) =>
        QueueMangaLockAsync(
            new RenameMangaTask(1, "New Title", true, $"operation-{taskId}"),
            taskId
        );

    /// <summary>Removes a task from the registry view, like a completed/cancelled task does.</summary>
    private async Task ReleaseMangaLockAsync(PersistedTask task)
    {
        await TaskQueueUiTestSupport.NotifyTaskRemovedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);
    }

    // ──────────────────────────── render helpers ─────────────────────────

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

    private static async Task SetTitleAsync(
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
    }

    /// <summary>Changes the chapter-merging setting through the real select binding.</summary>
    private static async Task SetMergeChapterPartsAsync(
        IRenderedComponent<EditManga> component,
        bool? value
    )
    {
        // The select only renders once the async manga load completes; on slower providers
        // (Npgsql) the first render has no select yet, so wait for it before querying.
        component.WaitForAssertion(
            () => Assert.NotEmpty(component.FindComponents<MudSelect<bool?>>()),
            TimeSpan.FromSeconds(10)
        );
        IRenderedComponent<MudSelect<bool?>> mergeSelect = component
            .FindComponents<MudSelect<bool?>>()
            .First();
        await component.InvokeAsync(() => mergeSelect.Instance.ValueChanged.InvokeAsync(value));
    }

    private static async Task SwitchToTabAsync(
        IRenderedComponent<EditManga> component,
        string tabText
    )
    {
        IElement tab = component
            .FindAll(".mud-tab")
            .First(t => t.TextContent.Contains(tabText, StringComparison.Ordinal));
        await component.InvokeAsync(() => tab.ClickAsync(new MouseEventArgs()));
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

    private static IElement? FindEnabledRunningCancelButton(
        IRenderedComponent<EditManga> component
    ) =>
        component
            .FindAll("button.rename-running-cancel-button")
            .FirstOrDefault(b =>
                !b.HasAttribute("disabled") && !b.ClassList.Contains("mud-disabled")
            );

    /// <summary>
    ///     Clicks the enabled running-cancel button. The lookup runs inside the dispatcher,
    ///     synchronously with the click (same staleness reason as the pending-cancel helper).
    /// </summary>
    private static Task ClickEnabledRunningCancelButtonAsync(
        IRenderedComponent<EditManga> component
    ) =>
        component.InvokeAsync(async () =>
        {
            IElement? cancelButton = FindEnabledRunningCancelButton(component);
            Assert.NotNull(cancelButton);
            await cancelButton!.ClickAsync(new MouseEventArgs());
        });

    private static IRenderedComponent<MudTextField<string>> TitleField(
        IRenderedComponent<EditManga> component
    ) => component.FindComponents<MudTextField<string>>().First();

    private static bool IsDisabled(IElement button) =>
        button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled");

    private static IElement FindFooterButton(
        IRenderedComponent<EditManga> component,
        string text
    ) => component.FindAll("button").First(b => b.TextContent.Trim() == text);

    // ─────────────────────────── warning alert ───────────────────────────

    [Fact]
    public async Task TitleDraftDiffers_ShowsQueuedRenameWarningBelowTitleField()
    {
        await SeedMangaAsync();
        IRenderedComponent<EditManga> component = RenderEditManga();
        component.WaitForAssertion(
            () => Assert.Empty(component.FindAll(".mud-alert")),
            TimeSpan.FromSeconds(10)
        );

        await SetTitleAsync(component, "New Title");

        component.WaitForAssertion(
            () =>
            {
                IElement alert = component.Find(".mud-alert");
                Assert.Contains(
                    "Saving queues a background task that moves the files and updates the metadata. The title stays unchanged until that task finishes.",
                    alert.TextContent
                );
                // The alert sits in the title field's container, directly after the field.
                IElement container = (IElement)alert.Parent!;
                bool titleFieldBeforeAlert = false;
                foreach (IElement child in container.Children)
                {
                    if (ReferenceEquals(child, alert))
                    {
                        break;
                    }
                    if (child.QuerySelector("input") is not null)
                    {
                        titleFieldBeforeAlert = true;
                    }
                }
                Assert.True(
                    titleFieldBeforeAlert,
                    "The queued-rename warning must sit below the title field, in the same container"
                );
            },
            TimeSpan.FromSeconds(10)
        );
    }

    // ─────────────────────────── rename save flow ────────────────────────

    [Fact]
    public async Task RenameSave_SavesOtherSettingsFirst_EnqueuesRenameTask_KeepsOldTitle_StaysOnDetails()
    {
        await SeedMangaAsync();

        RenameMangaTask? queuedTask = null;
        string? trackedTitleAtEnqueue = null;
        _taskQueue
            .EnqueueAsync(Arg.Any<RenameMangaTask>())
            .Returns(call =>
            {
                queuedTask = call.Arg<RenameMangaTask>();
                trackedTitleAtEnqueue = _dbContext
                    .ChangeTracker.Entries<Manga>()
                    .First(e => e.Entity.Id == 1)
                    .Entity.PrimaryTitle;
                return Task.CompletedTask;
            });
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns((RenameResult?)null);

        IRenderedComponent<EditManga> component = RenderEditManga();
        await SetTitleAsync(component, "New Title");
        await SetMergeChapterPartsAsync(component, true);

        // Add an alternative title through the real input path on the Alternative Titles tab.
        await SwitchToTabAsync(component, "Alternative Titles");
        IRenderedComponent<MudTextField<string>> altTitleField = component
            .FindComponents<MudTextField<string>>()
            .First(f => f.Instance.Label == "Alternative Title");
        await component.InvokeAsync(() =>
            altTitleField.Instance.ValueChanged.InvokeAsync("Alt One")
        );
        IElement addButton = FindFooterButton(component, "Add Title");
        await component.InvokeAsync(() => addButton.Click(new MouseEventArgs()));

        await InvokeSaveAndAwaitAsync(component);

        // The collision was resolved for the drafted title before anything was enqueued.
        await _metadataChanger
            .Received(1)
            .ResolveTitleCollisionAsync(1, "New Title", Arg.Any<CancellationToken>());

        // The rename was enqueued as a task with the correct payload, never applied inline.
        Assert.NotNull(queuedTask);
        Assert.Equal(1, queuedTask!.MangaId);
        Assert.Equal("New Title", queuedTask.TargetTitle);
        Assert.True(queuedTask.AddOldTitleToOtherTitles);
        Assert.False(string.IsNullOrEmpty(queuedTask.OperationId));
        _ = _metadataChanger
            .DidNotReceive()
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            );

        // At enqueue time the tracked entity still held the old title: the non-title drafts were
        // saved first and the title is only changed by the background task.
        Assert.Equal("Old Title", trackedTitleAtEnqueue);

        _snackbar
            .Received(1)
            .Add("Rename to \"New Title\" added to the task queue.", Severity.Info);

        // Stay on the details view: the rename runs as a background task.
        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        Assert.DoesNotContain("/mangas", navigation.Uri);

        // The persisted row kept the old title and gained the non-title settings and alt title.
        await using ApplicationDbContext verifyContext = _testDb.CreateContext();
        Manga persisted = await verifyContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.True(persisted.MergeChapterParts);
        Assert.Contains(persisted.OtherTitles, title => title.Title == "Alt One");

        // The queued task shows up as the lock/queued state: the indicator appears and the
        // pending task offers cancellation.
        await QueuePendingRenameLockAsync();
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("A background task is modifying this manga.", component.Markup);
                Assert.NotNull(FindEnabledCancelButton(component));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CollisionMerged_SavesOtherSettings_QueuesNoRename_ShowsMergeSnackbar()
    {
        await SeedMangaAsync();
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(RenameResult.Merged);

        IRenderedComponent<EditManga> component = RenderEditManga();
        await SetTitleAsync(component, "New Title");
        await SetMergeChapterPartsAsync(component, true);

        await InvokeSaveAndAwaitAsync(component);

        _snackbar
            .Received(1)
            .Add("A manga with this title already exists; merge queued", Severity.Info);
        // The resolver queues the merge itself; this page must not enqueue a rename.
        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());

        // The other settings were saved before the collision was resolved.
        await using ApplicationDbContext verifyContext = _testDb.CreateContext();
        Manga persisted = await verifyContext
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.True(persisted.MergeChapterParts);
        Assert.Equal("Old Title", persisted.PrimaryTitle);

        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        Assert.DoesNotContain("/mangas", navigation.Uri);
    }

    [Fact]
    public async Task CollisionCancelled_ResetsTitleDraft_SavesOtherSettings_Warns()
    {
        await SeedMangaAsync();
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(RenameResult.Cancelled);

        IRenderedComponent<EditManga> component = RenderEditManga();
        await SetTitleAsync(component, "New Title");
        await SetMergeChapterPartsAsync(component, true);

        await InvokeSaveAndAwaitAsync(component);

        _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());

        // The title draft resets to the persisted (old) title; the other settings stay saved.
        component.WaitForAssertion(
            () => Assert.Contains("Old Title", TitleField(component).Markup),
            TimeSpan.FromSeconds(10)
        );
        await using ApplicationDbContext verifyContext = _testDb.CreateContext();
        Manga persisted = await verifyContext
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.True(persisted.MergeChapterParts);
        Assert.Equal("Old Title", persisted.PrimaryTitle);

        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        Assert.DoesNotContain("/mangas", navigation.Uri);
    }

    [Fact]
    public async Task EnqueueFailure_KeepsOtherSettingsSaved_TitleOld_ErrorSnackbar()
    {
        await SeedMangaAsync();
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns((RenameResult?)null);
        _taskQueue
            .EnqueueAsync(Arg.Any<RenameMangaTask>())
            .Returns(Task.FromException(new InvalidOperationException("queue is full")));

        IRenderedComponent<EditManga> component = RenderEditManga();
        await SetTitleAsync(component, "New Title");
        await SetMergeChapterPartsAsync(component, true);

        await InvokeSaveAndAwaitAsync(component);

        _snackbar.Received(1).Add("Error: queue is full", Severity.Error);

        // The other settings are saved, the title stays old, the draft resets to it, and the
        // page stays on the details view.
        component.WaitForAssertion(
            () => Assert.Contains("Old Title", TitleField(component).Markup),
            TimeSpan.FromSeconds(10)
        );
        await using ApplicationDbContext verifyContext = _testDb.CreateContext();
        Manga persisted = await verifyContext
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.True(persisted.MergeChapterParts);
        Assert.Equal("Old Title", persisted.PrimaryTitle);

        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        Assert.DoesNotContain("/mangas", navigation.Uri);
    }

    // ─────────────────────────── external lock ───────────────────────────

    [Fact]
    public async Task ExternalPendingLock_DisablesInputsAndNavigation_Live_OffersPendingCancel()
    {
        await SeedMangaAsync();
        IRenderedComponent<EditManga> component = RenderEditManga();

        // Unlocked baseline: the title field and the cancel (navigate) button are enabled.
        component.WaitForAssertion(
            () =>
            {
                Assert.DoesNotContain("disabled", TitleField(component).Markup);
                Assert.False(IsDisabled(FindFooterButton(component, "Cancel")));
            },
            TimeSpan.FromSeconds(10)
        );

        // The lock appears while the page is open: every mutation input and the footer actions
        // disable live, and the pending rename offers cancellation.
        await QueuePendingRenameLockAsync();

        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("A background task is modifying this manga.", component.Markup);
                Assert.Contains("disabled", TitleField(component).Markup);
                Assert.True(IsDisabled(FindFooterButton(component, "Cancel")));
                Assert.True(IsDisabled(FindFooterButton(component, "Save Changes")));
                Assert.NotNull(FindEnabledCancelButton(component));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task ExternalDeleteLock_DisablesEmbeddedChapterActionsIncludingUpscale()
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

        // An external delete task locks the manga: the embedded ChapterList mounts disabled with
        // upscale disabled too (a delete removes the manga, so its output would be orphaned).
        await QueueMangaLockAsync(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            taskId: 43
        );

        // The page renders only a loading label until the async manga load completes; on slower
        // providers (Npgsql) the first render has no tabs yet, so wait for them before querying.
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll(".mud-tab"), tab =>
                    tab.TextContent.Contains("Chapters", StringComparison.Ordinal)
                ),
            TimeSpan.FromSeconds(10)
        );
        await component.InvokeAsync(() =>
            component
                .FindAll(".mud-tab")
                .First(tab => tab.TextContent.Contains("Chapters", StringComparison.Ordinal))
                .ClickAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () => Assert.NotEmpty(component.FindComponents<ChapterList>()),
            TimeSpan.FromSeconds(10)
        );
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("tr"), row =>
                    row.QuerySelectorAll("td").Any()
                    && row.TextContent.Contains("Chapter 1.cbz", StringComparison.Ordinal)
                ),
            TimeSpan.FromSeconds(10)
        );

        IElement chapterRow = component
            .FindAll("tr")
            .First(row =>
                row.QuerySelectorAll("td").Any()
                && row.TextContent.Contains("Chapter 1.cbz", StringComparison.Ordinal)
            );
        IElement upscaleButton = chapterRow.QuerySelectorAll("button[title='Upscale']").Single();
        IElement deleteButton = chapterRow
            .QuerySelectorAll("button[title='Delete chapter']")
            .Single();
        Assert.True(IsDisabled(upscaleButton));
        Assert.True(IsDisabled(deleteButton));

        // The lock indicator shows; a queued delete is cancellable now (only the running
        // deletion refuses), so the lock paper offers the queued-task cancel like a queued
        // rename does.
        Assert.Contains("A background task is modifying this manga.", component.Markup);
        Assert.NotNull(FindEnabledCancelButton(component));
    }

    [Fact]
    public async Task LockRelease_ReloadsPersistedNewTitle_UnlocksAndEnablesForm()
    {
        await SeedMangaAsync();
        IRenderedComponent<EditManga> component = RenderEditManga();
        PersistedTask task = await QueuePendingRenameLockAsync();
        component.WaitForAssertion(
            () => Assert.Contains("A background task is modifying this manga.", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        // The rename task commits the new title through its own context, then completes.
        await CommitThroughBackendAsync(async backendContext =>
        {
            Manga persistedManga = await backendContext
                .MangaSeries.Include(m => m.OtherTitles)
                .SingleAsync(m => m.Id == 1, CancellationToken.None)
                .ConfigureAwait(false);
            persistedManga.ChangePrimaryTitle("New Title", true);
            await backendContext.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        });
        await ReleaseMangaLockAsync(task);

        // The reload-on-release shows the committed title and unlocks the form.
        component.WaitForAssertion(
            () =>
            {
                Assert.DoesNotContain(
                    "A background task is modifying this manga.",
                    component.Markup
                );
                Assert.Contains("New Title", TitleField(component).Markup);
                Assert.DoesNotContain("disabled", TitleField(component).Markup);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task LockRelease_DisposingRenderer_CancelsInFlightReload()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync();
        IRenderedComponent<EditManga> component = RenderEditManga();
        PersistedTask task = await QueuePendingRenameLockAsync();
        component.WaitForAssertion(
            () => Assert.Contains("A background task is modifying this manga.", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        _interceptor.ResetObservedQueries();
        QueryGate gate = _interceptor.Block(c =>
            c.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        );
        await ReleaseMangaLockAsync(task);

        // The release drops the lock and renders, then starts the detached reload gated on the
        // circuit context. Wait until its query is in flight before disposing the component.
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, _interceptor.ActiveQueries);

        await DisposeComponentsAsync();

        // The reload query must observe the component's disposal cancellation instead of
        // outliving the renderer and racing the shared context's teardown.
        await gate.Canceled.WaitAsync(TimeSpan.FromSeconds(10), ct);
        for (int attempt = 0; attempt < 200 && _interceptor.ActiveQueries > 0; attempt++)
        {
            await Task.Delay(10, ct);
        }
        Assert.Equal(0, _interceptor.ActiveQueries);
    }

    [Fact]
    public async Task LockReleaseAfterRowDeleted_NavigatesToMangas()
    {
        await SeedMangaAsync();
        IRenderedComponent<EditManga> component = RenderEditManga();
        PersistedTask task = await QueueMangaLockAsync(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            taskId: 43
        );
        component.WaitForAssertion(
            () => Assert.Contains("A background task is modifying this manga.", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        // The delete task commits the row removal through its own context, then completes.
        await CommitThroughBackendAsync(async backendContext =>
        {
            Manga row = await backendContext
                .MangaSeries.SingleAsync(m => m.Id == 1, CancellationToken.None)
                .ConfigureAwait(false);
            backendContext.MangaSeries.Remove(row);
            await backendContext.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        });
        await ReleaseMangaLockAsync(task);

        // The release callback always re-renders (the lock indicator disappears) before it
        // awaits the gated reload, so this component-state wait is deterministic: it proves
        // the registry flush reached the circuit. The final NavigateTo re-renders nothing
        // (the component is not routed), so a render-driven WaitForAssertion on the URI would
        // never re-check after the reload lands — wait for the component-side signal first,
        // then poll the URI until the gated reload has navigated.
        component.WaitForAssertion(
            () =>
                Assert.DoesNotContain(
                    "A background task is modifying this manga.",
                    component.Markup
                ),
            TimeSpan.FromSeconds(10)
        );

        // The reload finds no row: the page leaves the details view. The gated reload after
        // the release render measured ~25 ms on PostgreSQL (Testcontainers round trips);
        // the bounded poll keeps the hard assertion without depending on renders.
        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        for (int attempt = 0; attempt < 200; attempt++)
        {
            if (navigation.Uri.EndsWith("/mangas", StringComparison.Ordinal))
            {
                break;
            }
            await Task.Delay(50, ct);
        }
        Assert.EndsWith("/mangas", navigation.Uri);
    }

    // ─────────────────────── pending-cancel outcomes ─────────────────────

    private async Task<(
        IRenderedComponent<EditManga> Component,
        PersistedTask Task
    )> RenderWithPendingRenameLockAsync()
    {
        await SeedMangaAsync();
        PersistedTask task = await QueuePendingRenameLockAsync();
        IRenderedComponent<EditManga> component = RenderEditManga();
        component.WaitForAssertion(
            () => Assert.NotNull(FindEnabledCancelButton(component)),
            TimeSpan.FromSeconds(10)
        );
        return (component, task);
    }

    [Fact]
    public async Task CancelPending_Removed_ShowsSuccess_UnlocksOnlyAfterRegistryUpdate()
    {
        _taskQueue.TryCancelPendingAsync(42).Returns(PendingCancelOutcome.Removed);
        (IRenderedComponent<EditManga> component, PersistedTask task) =
            await RenderWithPendingRenameLockAsync();

        await ClickEnabledCancelButtonAsync(component);

        // The success snackbar appears, but the lock only disappears once the registry reflects
        // the removal: the component never unlocks locally.
        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(42);
                _snackbar
                    .Received(1)
                    .Add("Pending task cancelled and removed from the queue", Severity.Success);
                Assert.Contains("A background task is modifying this manga.", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );

        await ReleaseMangaLockAsync(task);
        component.WaitForAssertion(
            () =>
            {
                Assert.DoesNotContain(
                    "A background task is modifying this manga.",
                    component.Markup
                );
                Assert.DoesNotContain("disabled", TitleField(component).Markup);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CancelPending_NotCancellable_Warns_StaysLocked()
    {
        _taskQueue.TryCancelPendingAsync(42).Returns(PendingCancelOutcome.NotCancellable);
        (IRenderedComponent<EditManga> component, PersistedTask _) =
            await RenderWithPendingRenameLockAsync();

        await ClickEnabledCancelButtonAsync(component);

        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(42);
                _snackbar
                    .Received(1)
                    .Add("This task cannot be cancelled while it is pending", Severity.Warning);
                Assert.Contains("A background task is modifying this manga.", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task CancelPending_NotFound_ShowsInfoSnackbar()
    {
        _taskQueue.TryCancelPendingAsync(42).Returns(PendingCancelOutcome.NotFound);
        (IRenderedComponent<EditManga> component, PersistedTask _) =
            await RenderWithPendingRenameLockAsync();

        await ClickEnabledCancelButtonAsync(component);

        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(42);
                _snackbar.Received(1).Add("The task no longer exists in the queue", Severity.Info);
                Assert.Contains("A background task is modifying this manga.", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CancelPendingDelete_Removed_ShowsSuccess_AndUnlocksOnlyAfterRegistryUpdate()
    {
        // A queued delete is cancellable like any other manga-mutation task: the lock paper
        // offers the queued-task cancel and the outcome handling is the same one rename gets.
        _taskQueue.TryCancelPendingAsync(43).Returns(PendingCancelOutcome.Removed);
        await SeedMangaAsync();
        PersistedTask task = await QueueMangaLockAsync(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            taskId: 43
        );
        IRenderedComponent<EditManga> component = RenderEditManga();
        component.WaitForAssertion(
            () => Assert.NotNull(FindEnabledCancelButton(component)),
            TimeSpan.FromSeconds(10)
        );

        await ClickEnabledCancelButtonAsync(component);

        // The success snackbar appears, but the lock only disappears once the registry
        // reflects the removal: the page never unlocks locally.
        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(43);
                _snackbar
                    .Received(1)
                    .Add("Pending task cancelled and removed from the queue", Severity.Success);
                Assert.Contains("A background task is modifying this manga.", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );

        await ReleaseMangaLockAsync(task);
        component.WaitForAssertion(
            () =>
            {
                Assert.DoesNotContain(
                    "A background task is modifying this manga.",
                    component.Markup
                );
                Assert.DoesNotContain("disabled", TitleField(component).Markup);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    // ─────────────────────── running-cancel outcomes ─────────────────────

    /// <summary>
    ///     Renders the page with a Processing rename lock on manga 1 (queued with the running
    ///     status before the first render, so the lock paper opens in the running state).
    /// </summary>
    private async Task<IRenderedComponent<EditManga>> RenderWithProcessingRenameLockAsync()
    {
        await SeedMangaAsync();
        await QueueMangaLockAsync(
            new RenameMangaTask(1, "New Title", true, "operation-42"),
            taskId: 42,
            status: PersistedTaskStatus.Processing
        );
        IRenderedComponent<EditManga> component = RenderEditManga();
        component.WaitForAssertion(
            () => Assert.NotNull(FindEnabledRunningCancelButton(component)),
            TimeSpan.FromSeconds(10)
        );
        return component;
    }

    [Fact]
    public async Task ProcessingRenameLock_OffersRunningCancel_ClickCallsTryCancelRunning()
    {
        _taskQueue.TryCancelRunningAsync(42).Returns(RunningCancelOutcome.Requested);
        IRenderedComponent<EditManga> component = await RenderWithProcessingRenameLockAsync();

        IElement runningCancelButton = FindEnabledRunningCancelButton(component)!;
        Assert.Contains("Cancel running task", runningCancelButton.TextContent);
        // The pending affordance is gone with the task's claim: the running cancel is distinct.
        Assert.Null(FindEnabledCancelButton(component));

        await ClickEnabledRunningCancelButtonAsync(component);

        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelRunningAsync(42);
                _snackbar
                    .Received(1)
                    .Add("Cancellation requested for the running task", Severity.Success);
                // Never unlock locally: the registry update is the only source of truth.
                Assert.Contains("A background task is modifying this manga.", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task ProcessingDeleteLock_OffersNoCancelAffordance()
    {
        await SeedMangaAsync();
        await QueueMangaLockAsync(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            taskId: 43,
            status: PersistedTaskStatus.Processing
        );
        IRenderedComponent<EditManga> component = RenderEditManga();
        component.WaitForAssertion(
            () => Assert.Contains("A background task is modifying this manga.", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        // A running delete refuses cancellation: no cancel affordance in any state.
        Assert.Empty(component.FindAll("button.rename-cancel-button"));
        Assert.Empty(component.FindAll("button.rename-running-cancel-button"));
        Assert.DoesNotContain("Cancelling…", component.Markup);
        Assert.DoesNotContain("Finalizing…", component.Markup);
    }

    [Fact]
    public async Task ProcessingRenameCancellationRequested_ShowsCancellingText_NoButton()
    {
        RenameMangaTask data = new(1, "New Title", true, "operation-42");
        Assert.True(data.Progress.TryRequestCancellation());
        await SeedMangaAsync();
        await QueueMangaLockAsync(data, taskId: 42, status: PersistedTaskStatus.Processing);
        IRenderedComponent<EditManga> component = RenderEditManga();
        component.WaitForAssertion(
            () => Assert.Contains("Cancelling…", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        Assert.Empty(component.FindAll("button.rename-cancel-button"));
        Assert.Empty(component.FindAll("button.rename-running-cancel-button"));
    }

    [Fact]
    public async Task ProcessingRenameFinalizing_ShowsFinalizingText_NoButton()
    {
        RenameMangaTask data = new(1, "New Title", true, "operation-42");
        Assert.True(data.Progress.TryEnterNonCancellablePhase());
        await SeedMangaAsync();
        await QueueMangaLockAsync(data, taskId: 42, status: PersistedTaskStatus.Processing);
        IRenderedComponent<EditManga> component = RenderEditManga();
        component.WaitForAssertion(
            () => Assert.Contains("Finalizing…", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        Assert.Empty(component.FindAll("button.rename-cancel-button"));
        Assert.Empty(component.FindAll("button.rename-running-cancel-button"));
    }

    [Fact]
    public async Task CancelRunning_NotCancellable_Warns_StaysLocked()
    {
        _taskQueue.TryCancelRunningAsync(42).Returns(RunningCancelOutcome.NotCancellable);
        IRenderedComponent<EditManga> component = await RenderWithProcessingRenameLockAsync();

        await ClickEnabledRunningCancelButtonAsync(component);

        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelRunningAsync(42);
                _snackbar
                    .Received(1)
                    .Add("This task cannot be cancelled while running", Severity.Warning);
                Assert.Contains("A background task is modifying this manga.", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    // ─────────────────────────── no-title save ───────────────────────────

    [Fact]
    public async Task Save_DisposingRenderer_DoesNotCancelInFlightSave()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync();
        IRenderedComponent<EditManga> component = RenderEditManga();
        await SetMergeChapterPartsAsync(component, true);

        // Hold the save's UPDATE in flight, then dispose the renderer while it is running: an
        // interactive save must not observe the component's disposal token.
        QueryGate gate = _interceptor.Block(c =>
            c.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && c.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        );

        IRenderedComponent<MudButton> saveButton = component
            .FindComponents<MudButton>()
            .First(b => b.Markup.Contains("Save Changes"));
        try
        {
            await component.InvokeAsync(() =>
            {
                _ = saveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
            });
            await gate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, _interceptor.ActiveQueries);

            await DisposeComponentsAsync();
        }
        finally
        {
            gate.Release();
        }

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga? persisted = null;
        for (int attempt = 0; attempt < 200; attempt++)
        {
            persisted = await verify
                .MangaSeries.AsNoTracking()
                .SingleOrDefaultAsync(m => m.Id == 1, ct);
            if (persisted?.MergeChapterParts == true && _interceptor.ActiveQueries == 0)
            {
                break;
            }
            await Task.Delay(50, ct);
        }
        Assert.True(
            persisted?.MergeChapterParts == true,
            "The in-flight save must persist after the renderer is disposed"
        );
        Assert.Equal(0, _interceptor.ActiveQueries);
    }

    [Fact]
    public async Task SaveWithoutTitleChange_PersistsSettings_NavigatesToMangas()
    {
        await SeedMangaAsync();
        IRenderedComponent<EditManga> component = RenderEditManga();
        await SetMergeChapterPartsAsync(component, true);

        await InvokeSaveAndAwaitAsync(component);

        _snackbar.Received(1).Add("Manga updated successfully.", Severity.Success);
        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());

        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        component.WaitForAssertion(
            () => Assert.EndsWith("/mangas", navigation.Uri),
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verifyContext = _testDb.CreateContext();
        Manga persisted = await verifyContext
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.True(persisted.MergeChapterParts);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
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
