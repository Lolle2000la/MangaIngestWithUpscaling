using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

/// <summary>
/// The live manga-lock surface of the <see cref="Mangas" /> page: locks derived from task-registry
/// updates that the page did not cause (enqueue, status transition, completion), the row and bulk
/// toolbar gating they drive, the coalesced table reload on release, the resource-subscription
/// lifecycle and the pending-/running-cancel outcomes.
/// <para>
/// Every lock transition is pushed through the registry's change hooks by the test itself and
/// flushed explicitly, so nothing races a background flush loop. The database is the
/// intercepting test database so the reload tests can count the page's queries exactly.
/// </para>
/// </summary>
public class MangaLiveLockTests : BunitContext
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly BlockingQueryInterceptor _interceptor = new();
    private InterceptingTestDatabase _testDb = null!;
    private ApplicationDbContext _dbContext = null!;
    private ITaskQueue _taskQueue = null!;
    private ISnackbar _snackbar = null!;

    // Real (unstarted) registry: nothing flushes until a test pushes a task through the
    // registry's change hooks, so every lock transition below is deterministic.
    private TaskRegistry _taskRegistry = null!;

    public MangaLiveLockTests()
    {
        _taskQueue = Substitute.For<ITaskQueue>();
        _snackbar = Substitute.For<ISnackbar>();
        _taskRegistry = TaskQueueUiTestSupport.CreateUnstartedRegistry();

        _testDb = InterceptingTestDatabase.Create(_interceptor, _interceptor.ReleaseAll);
        _dbContext = _testDb.Context;

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(Substitute.For<ILogger<Mangas>>());
        Services.AddSingleton(_dbContext);
        Services.AddSingleton(Substitute.For<IMangaMetadataChanger>());
        Services.AddSingleton(_taskQueue);
        Services.AddSingleton(_taskRegistry);
        Services.AddSingleton(TaskQueueUiTestSupport.CreateSchedulerSubstitute());
        Services.AddSingleton(Substitute.For<IDialogService>());
        Services.AddSingleton(_snackbar);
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

    private bool _librarySeeded;

    private async Task<Manga> SeedMangaAsync(int id, string title)
    {
        Library library;
        if (!_librarySeeded)
        {
            library = new Library
            {
                Id = 1,
                Name = "Test Library",
                IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
                NotUpscaledLibraryPath = "/test/library",
                UpscaledLibraryPath = "/test/upscaled",
                FilterRules = new List<LibraryFilterRule>(),
                RenameRules = new ObservableCollection<LibraryRenameRule>(),
            };
            _dbContext.Libraries.Add(library);
            _librarySeeded = true;
        }
        else
        {
            library = await _dbContext.Libraries.SingleAsync(
                l => l.Id == 1,
                CancellationToken.None
            );
        }

        var manga = new Manga
        {
            Id = id,
            PrimaryTitle = title,
            Library = library,
            LibraryId = library.Id,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return manga;
    }

    // ─────────────────────────── lock helpers ────────────────────────────

    private async Task<PersistedTask> QueueLockAsync(BaseTask data, int taskId)
    {
        PersistedTask task = new()
        {
            Id = taskId,
            Data = data,
            Status = PersistedTaskStatus.Pending,
            Order = 1,
            CreatedAt = DateTime.UtcNow,
        };
        await TaskQueueUiTestSupport.NotifyTaskChangedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);
        return task;
    }

    private Task<PersistedTask> QueuePendingRenameLockAsync(int mangaId, int taskId = 42) =>
        QueueLockAsync(
            new RenameMangaTask(mangaId, "New Title", true, $"operation-{taskId}"),
            taskId
        );

    /// <summary>Removes a task from the registry view, like a completed/cancelled task does.</summary>
    private async Task ReleaseLockAsync(PersistedTask task)
    {
        await TaskQueueUiTestSupport.NotifyTaskRemovedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);
    }

    /// <summary>
    /// Moves a task to a terminal status through the change hook, like the queue reports a
    /// completion: the row stays in the registry but stops locking.
    /// </summary>
    private async Task CompleteLockAsync(PersistedTask task, PersistedTaskStatus status)
    {
        task.Status = status;
        await TaskQueueUiTestSupport.NotifyTaskChangedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);
    }

    // ──────────────────────────── render/queries ─────────────────────────

    private IRenderedComponent<Mangas> RenderPage()
    {
        RenderFragment popover = builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
        };
        Render(popover);
        return Render<Mangas>();
    }

    private static IElement FindRow(IRenderedComponent<Mangas> component, string title) =>
        component
            .FindAll("tr")
            .First(tr => tr.QuerySelectorAll("td").Any() && tr.TextContent.Contains(title));

    private static bool RowShowsLockIcon(IRenderedComponent<Mangas> component, string title) =>
        FindRow(component, title)
            .QuerySelector("td[data-label='Title']")!
            .InnerHtml.Contains("M18 8h-1V6", StringComparison.Ordinal);

    private static IElement FindButton(
        IRenderedComponent<Mangas> component,
        string titleAttribute
    ) => component.FindAll("button").First(b => b.GetAttribute("title") == titleAttribute);

    private static bool IsDisabled(IElement button) =>
        button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled");

    private static async Task WaitForRowsAsync(
        IRenderedComponent<Mangas> component,
        params string[] titles
    )
    {
        component.WaitForAssertion(
            () => Assert.All(titles, title => FindRow(component, title)),
            TimeSpan.FromSeconds(10)
        );
    }

    private static bool IsMangaSeriesQuery(System.Data.Common.DbCommand command) =>
        command.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase);

    // ─────────────────────────── lock rendering ──────────────────────────

    [Fact]
    public async Task QueuedRenameTask_LocksRow_DisablesEditAndDelete_KeepsUpscaleEnabled_OffersPendingCancel()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");

        // Unlocked baseline: the edit link is a real anchor, every row action is enabled.
        Assert.NotNull(page.Find("a[href='mangas/1']"));
        Assert.False(IsDisabled(FindButton(page, "Upscale")));
        Assert.False(IsDisabled(FindButton(page, "Tooltip_Delete")));
        Assert.Empty(page.FindAll("button[title='Cancel the queued task for this manga']"));

        PersistedTask task = await QueuePendingRenameLockAsync(1);

        page.WaitForAssertion(
            () => Assert.True(RowShowsLockIcon(page, "Lock Test Manga")),
            TimeSpan.FromSeconds(10)
        );

        // The edit anchor is gone (a disabled icon button replaces it), delete is disabled,
        // upscale stays enabled and the pending task offers cancellation.
        Assert.Empty(page.FindAll("a[href='mangas/1']"));
        Assert.True(IsDisabled(FindButton(page, "Tooltip_Delete")));
        Assert.False(IsDisabled(FindButton(page, "Upscale")));
        Assert.NotNull(page.Find("button[title='Cancel the queued task for this manga']"));
        _ = task;
    }

    [Fact]
    public async Task QueuedDeleteTask_DisablesUpscale_OffersPendingCancel()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");

        await QueueLockAsync(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            43
        );

        page.WaitForAssertion(
            () =>
            {
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
                Assert.True(IsDisabled(FindButton(page, "Upscale")));
                Assert.True(IsDisabled(FindButton(page, "Tooltip_Delete")));
                // A queued delete is cancellable (only the running deletion refuses): the
                // row offers the same queued-task cancel affordance a queued rename does.
                Assert.NotNull(page.Find("button[title='Cancel the queued task for this manga']"));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task QueuedMergeTask_LocksEveryParticipantRow_KeepsUpscaleEnabled_OffersPendingCancel()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga primary = await SeedMangaAsync(1, "Primary Manga");
        Manga other = await SeedMangaAsync(2, "Merged Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Primary Manga", "Merged Manga");

        await QueueLockAsync(new MergeMangaTask(primary, [other]), 44);

        page.WaitForAssertion(
            () =>
            {
                // The merge locks the target and every merged manga.
                Assert.True(RowShowsLockIcon(page, "Primary Manga"));
                Assert.True(RowShowsLockIcon(page, "Merged Manga"));
                Assert.All(page.FindAll("button[title='Upscale']"), b =>
                    Assert.False(IsDisabled(b))
                );
                Assert.True(IsDisabled(FindButton(page, "Tooltip_Delete")));
                // A pending merge is cancellable: every row the merge locks offers the cancel
                // affordance (both buttons pull the same task out of the queue).
                Assert.Equal(
                    2,
                    page.FindAll("button[title='Cancel the queued task for this manga']").Count
                );
            },
            TimeSpan.FromSeconds(10)
        );
    }

    // ─────────────────────────── lock release ────────────────────────────

    [Fact]
    public async Task LockReleasedOnCompleted_UnlocksRow_ReloadsTheTableExactlyOnce()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");

        PersistedTask task = await QueuePendingRenameLockAsync(1);
        page.WaitForAssertion(
            () => Assert.True(RowShowsLockIcon(page, "Lock Test Manga")),
            TimeSpan.FromSeconds(10)
        );

        _interceptor.ResetObservedQueries();
        QueryGate gate = _interceptor.Block(IsMangaSeriesQuery);

        // Completion: the task reports its terminal status, the lock projection drops it.
        await CompleteLockAsync(task, PersistedTaskStatus.Completed);

        // The release triggers exactly one table reload; hold its first query in the gate so a
        // second, stacked reload could not start unnoticed.
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, _interceptor.QueryCount);
        Assert.False(RowShowsLockIcon(page, "Lock Test Manga"));

        gate.Release();
        // One reload is three commands: the COUNT, the paged main query and EF's separate
        // collection-include query for the rows' Chapters.
        page.WaitForAssertion(
            () => Assert.Equal(3, _interceptor.QueryCount),
            TimeSpan.FromSeconds(10)
        );

        // Exactly one table reload ran (one COUNT query) and nothing may add more afterwards.
        await Task.Delay(300, ct);
        Assert.Equal(1, CountReloadQueries());
        Assert.Equal(3, _interceptor.QueryCount);
        Assert.Equal(1, _interceptor.MaxConcurrentQueries);
        Assert.False(RowShowsLockIcon(page, "Lock Test Manga"));
    }

    /// <summary>
    ///     Counts the reloads by their COUNT command: a table reload always starts with one. The
    ///     match is case-insensitive because the providers spell it differently (SQLite's
    ///     <c>SELECT COUNT(*)</c>, Npgsql's <c>SELECT count(*)::int</c>).
    /// </summary>
    private int CountReloadQueries() =>
        _interceptor.CommandTexts.Count(c =>
            c.Contains("SELECT COUNT(*)", StringComparison.OrdinalIgnoreCase)
        );

    [Fact]
    public async Task LockReleasedOnCanceled_UnlocksRow()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");

        PersistedTask task = await QueuePendingRenameLockAsync(1);
        page.WaitForAssertion(
            () => Assert.True(RowShowsLockIcon(page, "Lock Test Manga")),
            TimeSpan.FromSeconds(10)
        );

        await CompleteLockAsync(task, PersistedTaskStatus.Canceled);

        page.WaitForAssertion(
            () =>
            {
                Assert.False(RowShowsLockIcon(page, "Lock Test Manga"));
                Assert.NotNull(page.Find("a[href='mangas/1']"));
                Assert.False(IsDisabled(FindButton(page, "Tooltip_Delete")));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CoalescedReload_SecondReleaseDuringInFlightReload_RunsOneExtraReloadNotConcurrentOnes()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(1, "First Manga");
        await SeedMangaAsync(2, "Second Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "First Manga", "Second Manga");

        PersistedTask first = await QueuePendingRenameLockAsync(1, taskId: 42);
        PersistedTask second = await QueueLockAsync(
            new RenameMangaTask(2, "Other Title", true, "operation-43"),
            taskId: 43
        );
        page.WaitForAssertion(
            () =>
            {
                Assert.True(RowShowsLockIcon(page, "First Manga"));
                Assert.True(RowShowsLockIcon(page, "Second Manga"));
            },
            TimeSpan.FromSeconds(10)
        );

        _interceptor.ResetObservedQueries();
        QueryGate gate = _interceptor.Block(IsMangaSeriesQuery);

        // Release the first lock: the coalesced reload starts and its first query holds the gate.
        await ReleaseLockAsync(first);
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
        page.WaitForAssertion(
            () =>
            {
                Assert.False(RowShowsLockIcon(page, "First Manga"));
                Assert.True(RowShowsLockIcon(page, "Second Manga"));
            },
            TimeSpan.FromSeconds(10)
        );

        // Release the second lock while that reload is still in flight: the request must be
        // remembered, not stacked into a second concurrent query.
        await ReleaseLockAsync(second);
        page.WaitForAssertion(
            () => Assert.False(RowShowsLockIcon(page, "Second Manga")),
            TimeSpan.FromSeconds(10)
        );
        await Task.Delay(200, ct);
        Assert.Equal(1, _interceptor.QueryCount);
        Assert.Equal(1, _interceptor.MaxConcurrentQueries);

        gate.Release();
        // The drained extra reload runs after the first finishes: two sequential reloads, three
        // commands each (COUNT, paged main query, Chapters collection include), never concurrent.
        page.WaitForAssertion(
            () => Assert.Equal(6, _interceptor.QueryCount),
            TimeSpan.FromSeconds(10)
        );

        await Task.Delay(300, ct);
        Assert.Equal(2, CountReloadQueries());
        Assert.Equal(6, _interceptor.QueryCount);
        Assert.Equal(1, _interceptor.MaxConcurrentQueries);
    }

    // ───────────────────────── subscription lifecycle ────────────────────

    [Fact]
    public async Task SubscriptionKeys_TrackDisplayedMangas_ResubscribeOnFilterChange()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(1, "First Manga");
        await SeedMangaAsync(2, "Second Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "First Manga", "Second Manga");

        // One subscription watching exactly the displayed manga ids.
        IReadOnlyList<HashSet<TaskResourceKey>> subscriptions =
            TaskQueueUiTestSupport.GetSubscribedKeys(_taskRegistry);
        HashSet<TaskResourceKey> keys = Assert.Single(subscriptions);
        Assert.Equal(
            new HashSet<TaskResourceKey> { TaskResourceKey.Manga(1), TaskResourceKey.Manga(2) },
            keys
        );

        // Land on the page route so the search navigation round-trips through the page's own
        // location handler, then filter through the real search field path.
        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        await page.InvokeAsync(() => navigation.NavigateTo("/mangas"));
        await WaitForRowsAsync(page, "First Manga", "Second Manga");

        FieldInfo searchField = typeof(Mangas).GetField("_searchInput", PrivateInstance)!;
        MethodInfo searchChanged = typeof(Mangas).GetMethod(
            "OnSearchInputChanged",
            PrivateInstance
        )!;
        searchField.SetValue(page.Instance, "Second");
        await page.InvokeAsync(() => searchChanged.Invoke(page.Instance, null));

        // The throttled search navigates and reloads; the subscription is rebuilt for the
        // filtered row set only.
        page.WaitForAssertion(
            () =>
            {
                IReadOnlyList<HashSet<TaskResourceKey>> resubscribed =
                    TaskQueueUiTestSupport.GetSubscribedKeys(_taskRegistry);
                HashSet<TaskResourceKey> filtered = Assert.Single(resubscribed);
                Assert.Equal(TaskResourceKey.Manga(2), Assert.Single(filtered));
            },
            TimeSpan.FromSeconds(10)
        );
        _ = ct;
    }

    [Fact]
    public async Task ComponentDispose_UnsubscribesEveryKey()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(1, "First Manga");
        await SeedMangaAsync(2, "Second Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "First Manga", "Second Manga");

        IReadOnlyList<HashSet<TaskResourceKey>> subscriptions =
            TaskQueueUiTestSupport.GetSubscribedKeys(_taskRegistry);
        Assert.Single(subscriptions);

        // bUnit's RenderedComponent.Dispose only marks the wrapper; it does not dispose the
        // Blazor component (that happens with the renderer at teardown). Dispose the instance
        // directly, as the bUnit docs recommend for asserting IDisposable component teardown.
        page.Instance.Dispose();

        Assert.Empty(TaskQueueUiTestSupport.GetSubscribedKeys(_taskRegistry));
        _ = ct;
    }

    [Fact]
    public async Task Dispose_DuringInFlightWork_LockCallbacksAndResubscribeAreNoOps()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(1, "First Manga");
        await SeedMangaAsync(2, "Second Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "First Manga", "Second Manga");

        page.Instance.Dispose();

        // Navigation disposed the page while a registry flush or a table reload could still
        // land: the lock-change callback must not marshal into the dead circuit, and a
        // resubscribe for a different id set must not leak a new subscription.
        MethodInfo locksChanged = typeof(Mangas).GetMethod("OnMangaLocksChanged", PrivateInstance)!;
        locksChanged.Invoke(page.Instance, [TaskResourceSnapshot.Empty]);

        MethodInfo resubscribe = typeof(Mangas).GetMethod("ResubscribeLocks", PrivateInstance)!;
        resubscribe.Invoke(
            page.Instance,
            [
                new List<Manga>
                {
                    new Manga { Id = 3, PrimaryTitle = "Later Manga" },
                },
            ]
        );

        Assert.Empty(TaskQueueUiTestSupport.GetSubscribedKeys(_taskRegistry));
        _ = ct;
    }

    // ───────────────────────── pending-cancel outcomes ───────────────────

    private async Task<IRenderedComponent<Mangas>> RenderWithPendingRenameLockAsync()
    {
        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");
        PersistedTask task = await QueuePendingRenameLockAsync(1);
        page.WaitForAssertion(
            () =>
                Assert.NotNull(page.Find("button[title='Cancel the queued task for this manga']")),
            TimeSpan.FromSeconds(10)
        );
        return page;
    }

    [Fact]
    public async Task CancelPending_RemovedOutcome_ShowsSuccessSnackbar_AndUnlocksOnlyViaRegistryUpdate()
    {
        _taskQueue.TryCancelPendingAsync(42).Returns(PendingCancelOutcome.Removed);
        IRenderedComponent<Mangas> page = await RenderWithPendingRenameLockAsync();

        IElement cancelButton = page.Find("button[title='Cancel the queued task for this manga']");
        await page.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(42);
                _snackbar
                    .Received(1)
                    .Add("Pending task cancelled and removed from the queue", Severity.Success);
                // The component never unlocks locally: the row stays locked until the registry
                // reflects the removal.
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CancelPending_NotPendingOutcome_WarnsAndStaysLocked()
    {
        _taskQueue.TryCancelPendingAsync(42).Returns(PendingCancelOutcome.NotPending);
        IRenderedComponent<Mangas> page = await RenderWithPendingRenameLockAsync();

        IElement cancelButton = page.Find("button[title='Cancel the queued task for this manga']");
        await page.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(42);
                _snackbar
                    .Received(1)
                    .Add(
                        "The task is no longer pending; it may have started or already finished. The manga stays locked until it completes.",
                        Severity.Warning
                    );
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task CancelPending_NotCancellableOutcome_WarnsAndStaysLocked()
    {
        _taskQueue.TryCancelPendingAsync(42).Returns(PendingCancelOutcome.NotCancellable);
        IRenderedComponent<Mangas> page = await RenderWithPendingRenameLockAsync();

        IElement cancelButton = page.Find("button[title='Cancel the queued task for this manga']");
        await page.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(42);
                _snackbar
                    .Received(1)
                    .Add("This task cannot be cancelled while it is pending", Severity.Warning);
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CancelPending_NotFoundOutcome_ShowsInfoSnackbar()
    {
        _taskQueue.TryCancelPendingAsync(42).Returns(PendingCancelOutcome.NotFound);
        IRenderedComponent<Mangas> page = await RenderWithPendingRenameLockAsync();

        IElement cancelButton = page.Find("button[title='Cancel the queued task for this manga']");
        await page.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(42);
                _snackbar.Received(1).Add("The task no longer exists in the queue", Severity.Info);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CancelPendingDelete_Removed_ShowsSuccessSnackbar_AndUnlocksOnlyViaRegistryUpdate()
    {
        // A queued delete is cancellable like any other manga-mutation task: the row offers the
        // pending cancel and the outcome handling is the same one rename gets.
        _taskQueue.TryCancelPendingAsync(43).Returns(PendingCancelOutcome.Removed);
        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");

        await QueueLockAsync(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            43
        );
        page.WaitForAssertion(
            () =>
                Assert.NotNull(page.Find("button[title='Cancel the queued task for this manga']")),
            TimeSpan.FromSeconds(10)
        );

        IElement cancelButton = page.Find("button[title='Cancel the queued task for this manga']");
        await page.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(43);
                _snackbar
                    .Received(1)
                    .Add("Pending task cancelled and removed from the queue", Severity.Success);
                // The component never unlocks locally: the row stays locked until the registry
                // reflects the removal.
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    // ───────────────────────── running-cancel (Processing) ───────────────

    /// <summary>
    ///     Renders the page with a Processing rename lock on manga 1: the task is queued first,
    ///     then claimed through the change hook, so the row flips from pending to the running
    ///     state and the running-cancel affordance appears.
    /// </summary>
    private async Task<IRenderedComponent<Mangas>> RenderWithProcessingRenameLockAsync(
        int taskId = 42
    )
    {
        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");

        PersistedTask task = await QueueLockAsync(
            new RenameMangaTask(1, "New Title", true, $"operation-{taskId}"),
            taskId
        );
        await CompleteLockAsync(task, PersistedTaskStatus.Processing);

        page.WaitForAssertion(
            () => Assert.NotNull(page.Find("button.cancel-running-task-button")),
            TimeSpan.FromSeconds(10)
        );
        return page;
    }

    [Fact]
    public async Task ProcessingRenameLock_OffersRunningCancel_ClickCallsTryCancelRunning_AndStaysLocked()
    {
        _taskQueue.TryCancelRunningAsync(42).Returns(RunningCancelOutcome.Requested);
        IRenderedComponent<Mangas> page = await RenderWithProcessingRenameLockAsync();

        IElement runningCancelButton = page.Find("button.cancel-running-task-button");
        Assert.Equal(
            "Cancel the running task for this manga",
            runningCancelButton.GetAttribute("title")
        );
        Assert.False(IsDisabled(runningCancelButton));
        // The pending affordance is gone with the task's claim: the running cancel is distinct.
        Assert.Empty(page.FindAll("button[title='Cancel the queued task for this manga']"));

        await page.InvokeAsync(() => runningCancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelRunningAsync(42);
                _snackbar
                    .Received(1)
                    .Add("Cancellation requested for the running task", Severity.Success);
                // Never unlock locally: the registry update is the only source of truth.
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task ProcessingRenameCancellationRequested_ShowsDisabledCancellingButton_NoCancelPossible()
    {
        RenameMangaTask data = new(1, "New Title", true, "operation-42");
        Assert.True(data.Progress.TryRequestCancellation());

        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");

        PersistedTask task = await QueueLockAsync(data, 42);
        await CompleteLockAsync(task, PersistedTaskStatus.Processing);

        page.WaitForAssertion(
            () =>
            {
                IElement cancellingButton = page.Find("button[title='Cancelling…']");
                Assert.True(IsDisabled(cancellingButton));
                Assert.Empty(page.FindAll("button.cancel-running-task-button"));
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );

        // The cancelling state offers no click path: the queue was never asked to cancel.
        await _taskQueue.DidNotReceive().TryCancelRunningAsync(Arg.Any<int>());
    }

    [Fact]
    public async Task ProcessingRenameFinalizing_ShowsFinalizingCaption_NoCancelAffordance()
    {
        RenameMangaTask data = new(1, "New Title", true, "operation-42");
        Assert.True(data.Progress.TryEnterNonCancellablePhase());

        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");

        PersistedTask task = await QueueLockAsync(data, 42);
        await CompleteLockAsync(task, PersistedTaskStatus.Processing);

        page.WaitForAssertion(
            () =>
            {
                Assert.Contains("Finalizing…", FindRow(page, "Lock Test Manga").TextContent);
                Assert.Empty(page.FindAll("button.cancel-running-task-button"));
                Assert.Empty(page.FindAll("button[title='Cancelling…']"));
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task ProcessingDeleteLock_OffersNoCancelAffordance_StaysLocked()
    {
        await SeedMangaAsync(1, "Lock Test Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Lock Test Manga");

        PersistedTask task = await QueueLockAsync(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            43
        );
        await CompleteLockAsync(task, PersistedTaskStatus.Processing);

        page.WaitForAssertion(
            () =>
            {
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
                // A delete lock stops upscaling while the manga is about to disappear.
                Assert.True(IsDisabled(FindButton(page, "Upscale")));
                // A running delete refuses cancellation and is neither cancelling nor
                // finalizing here: no affordance at all.
                Assert.Empty(page.FindAll("button.cancel-running-task-button"));
                Assert.Empty(page.FindAll("button[title='Cancel the queued task for this manga']"));
                Assert.Empty(page.FindAll("button[title='Cancelling…']"));
                Assert.DoesNotContain("Finalizing…", FindRow(page, "Lock Test Manga").TextContent);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CancelRunning_NotCancellableOutcome_WarnsAndStaysLocked()
    {
        _taskQueue.TryCancelRunningAsync(42).Returns(RunningCancelOutcome.NotCancellable);
        IRenderedComponent<Mangas> page = await RenderWithProcessingRenameLockAsync();

        IElement runningCancelButton = page.Find("button.cancel-running-task-button");
        await page.InvokeAsync(() => runningCancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelRunningAsync(42);
                _snackbar
                    .Received(1)
                    .Add("This task cannot be cancelled while running", Severity.Warning);
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CancelRunning_NotProcessingOutcome_WarnsAndStaysLocked()
    {
        _taskQueue.TryCancelRunningAsync(42).Returns(RunningCancelOutcome.NotProcessing);
        IRenderedComponent<Mangas> page = await RenderWithProcessingRenameLockAsync();

        IElement runningCancelButton = page.Find("button.cancel-running-task-button");
        await page.InvokeAsync(() => runningCancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelRunningAsync(42);
                _snackbar.Received(1).Add("The task is no longer running", Severity.Warning);
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task CancelRunning_NotFoundOutcome_ShowsInfoSnackbar()
    {
        _taskQueue.TryCancelRunningAsync(42).Returns(RunningCancelOutcome.NotFound);
        IRenderedComponent<Mangas> page = await RenderWithProcessingRenameLockAsync();

        IElement runningCancelButton = page.Find("button.cancel-running-task-button");
        await page.InvokeAsync(() => runningCancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelRunningAsync(42);
                _snackbar.Received(1).Add("The task no longer exists in the queue", Severity.Info);
                Assert.True(RowShowsLockIcon(page, "Lock Test Manga"));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    // ───────────────────────── bulk toolbar gating ───────────────────────

    private static void SelectMangas(IRenderedComponent<Mangas> page, params Manga[] mangas)
    {
        FieldInfo field = typeof(Mangas).GetField("selectedMangas", PrivateInstance)!;
        HashSet<Manga> selected = (HashSet<Manga>)field.GetValue(page.Instance)!;
        foreach (Manga manga in mangas)
        {
            selected.Add(manga);
        }

        // Re-render so the toolbar bindings re-evaluate the selection.
        page.Render();
    }

    private static IElement FindToolbarButton(IRenderedComponent<Mangas> page, string text) =>
        page.FindAll("button").First(b => b.TextContent.Contains(text));

    [Fact]
    public async Task BulkToolbar_MergeMoveDelete_DisabledWhenSelectedMangaLocked()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga locked = await SeedMangaAsync(1, "Locked Manga");
        Manga unlocked = await SeedMangaAsync(2, "Unlocked Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "Locked Manga", "Unlocked Manga");

        await QueuePendingRenameLockAsync(1);
        page.WaitForAssertion(
            () => Assert.True(RowShowsLockIcon(page, "Locked Manga")),
            TimeSpan.FromSeconds(10)
        );

        // Merge needs two selections, so select the locked manga plus an unlocked one.
        SelectMangas(page, locked, unlocked);

        page.WaitForAssertion(
            () =>
            {
                Assert.True(IsDisabled(FindToolbarButton(page, "MergeSelected")));
                Assert.True(IsDisabled(FindToolbarButton(page, "MoveSelected")));
                Assert.True(IsDisabled(FindToolbarButton(page, "DeleteSelected")));
            },
            TimeSpan.FromSeconds(10)
        );
        _ = ct;
    }

    [Fact]
    public async Task BulkToolbar_EnabledWhenSelectionIsUnlocked()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga first = await SeedMangaAsync(1, "First Manga");
        Manga second = await SeedMangaAsync(2, "Second Manga");
        IRenderedComponent<Mangas> page = RenderPage();
        await WaitForRowsAsync(page, "First Manga", "Second Manga");

        SelectMangas(page, first, second);

        page.WaitForAssertion(
            () =>
            {
                Assert.False(IsDisabled(FindToolbarButton(page, "MergeSelected")));
                Assert.False(IsDisabled(FindToolbarButton(page, "MoveSelected")));
                Assert.False(IsDisabled(FindToolbarButton(page, "DeleteSelected")));
            },
            TimeSpan.FromSeconds(10)
        );
        _ = ct;
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _interceptor.ReleaseAll();
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);

        if (_testDb is not null)
        {
            InterceptingTestDatabase testDb = _testDb;
            _testDb = null!;
            await testDb.DisposeAsync().ConfigureAwait(false);
        }
    }
}
