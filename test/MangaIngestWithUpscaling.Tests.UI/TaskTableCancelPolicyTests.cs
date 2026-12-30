using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using MangaIngestWithUpscaling.Components.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

/// <summary>
/// The row-action policy of the <see cref="TaskTable" />, driven through the
/// <c>Tasks</c> parameter so every rendered row comes from the test: which of Run Now / Cancel
/// pending / Cancel running / Retry / Delete a row offers per status and payload, the
/// Cancelling/Finalizing/Not-cancellable states, and which callback each button fires.
/// </summary>
public class TaskTableCancelPolicyTests : BunitContext
{
    // Material icon path prefixes inside the button markup (MudBlazor 9.15.0 icon constants).
    private const string CancelIcon = "M12 2C6.47";
    private const string DeleteIcon = "M6 19c0";
    private const string RefreshIcon = "M17.65 6.35";
    private const string PlayArrowIcon = "M8 5v14l11-7z";

    public TaskTableCancelPolicyTests()
    {
        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(Substitute.For<ILogger<TaskTable>>());

        // The describer names the row after its payload (plus the rename operation id) so every
        // rendered row is identifiable by text.
        var describer = Substitute.For<ITaskDescriber<BaseTask>>();
        describer
            .GetTitleAsync(Arg.Any<BaseTask>())
            .Returns(ci =>
            {
                BaseTask task = (BaseTask)ci[0];
                return Task.FromResult(
                    task is RenameMangaTask rename
                        ? $"Rename:{rename.OperationId}"
                        : task.GetType().Name
                );
            });
        var factory = Substitute.For<ITaskDescriberFactory>();
        factory.GetDescriber(Arg.Any<BaseTask>()).Returns(describer);
        Services.AddSingleton(factory);

        // A registry substitute returns empty snapshots, so any rendered row must have come from
        // the caller-supplied Tasks collection.
        var scheduler = TaskQueueUiTestSupport.CreateSchedulerSubstitute();
        var queue = TaskQueueUiTestSupport.CreateQueueSubstitute(scheduler);
        var distributed = TaskQueueUiTestSupport.CreateDistributedProcessorSubstitute(
            queue,
            scheduler
        );
        Services.AddSingleton(scheduler);
        Services.AddSingleton(distributed);
        Services.AddSingleton(
            Substitute.For<TaskRegistry>(
                Substitute.For<IServiceScopeFactory>(),
                queue,
                distributed,
                scheduler,
                null!
            )
        );

        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("mudPopover.initialize").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.connect").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.updatekey").SetVoidResult();
        JSInterop.SetupVoid("mudScrollManager.lockScroll").SetVoidResult();
        JSInterop.SetupVoid("mudScrollListener.listenForScroll").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.focusFirst").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.focusLast").SetVoidResult();
    }

    // ─────────────────────────── render helpers ──────────────────────────

    private PersistedTask BuildTask(
        BaseTask data,
        PersistedTaskStatus status,
        int retryCount = 0
    ) =>
        new()
        {
            Id = 1,
            Data = data,
            Status = status,
            Order = 1,
            CreatedAt = DateTime.UtcNow,
            RetryCount = retryCount,
        };

    private IRenderedComponent<TaskTable> RenderWith(
        PersistedTask task,
        Action<PersistedTask>? onCancelPending = null,
        Action<PersistedTask>? onCancel = null,
        Action<PersistedTask>? onDelete = null,
        Action<PersistedTask>? onRetryFailed = null
    )
    {
        IRenderedComponent<TaskTable> table = Render<TaskTable>(parameters =>
        {
            parameters.Add(p => p.Tasks, new List<PersistedTask> { task });
            parameters.Add(p => p.Upscale, false);
            if (onCancelPending is not null)
            {
                parameters.Add(
                    p => p.OnCancelPending,
                    Microsoft.AspNetCore.Components.EventCallback.Factory.Create<PersistedTask>(
                        this,
                        onCancelPending
                    )
                );
            }
            if (onCancel is not null)
            {
                parameters.Add(
                    p => p.OnCancel,
                    Microsoft.AspNetCore.Components.EventCallback.Factory.Create<PersistedTask>(
                        this,
                        onCancel
                    )
                );
            }
            if (onDelete is not null)
            {
                parameters.Add(
                    p => p.OnDelete,
                    Microsoft.AspNetCore.Components.EventCallback.Factory.Create<PersistedTask>(
                        this,
                        onDelete
                    )
                );
            }
            if (onRetryFailed is not null)
            {
                parameters.Add(
                    p => p.OnRetryFailed,
                    Microsoft.AspNetCore.Components.EventCallback.Factory.Create<PersistedTask>(
                        this,
                        onRetryFailed
                    )
                );
            }
        });

        table.WaitForAssertion(
            () => Assert.Contains(table.FindAll("tr"), tr => tr.QuerySelectorAll("td").Any()),
            TimeSpan.FromSeconds(10)
        );
        return table;
    }

    private static IElement OnlyRow(IRenderedComponent<TaskTable> table) =>
        table.FindAll("tr").First(tr => tr.QuerySelectorAll("td").Any());

    private static bool RowHasIcon(IElement row, string pathFragment) =>
        row.QuerySelectorAll("button")
            .Any(b => b.InnerHtml.Contains(pathFragment, StringComparison.Ordinal));

    private static IElement FindButtonByTitle(IElement row, string title) =>
        row.QuerySelectorAll($"button[title='{title}']").Single();

    private static bool IsDisabled(IElement button) =>
        button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled");

    // ───────────────────────────── pending rows ──────────────────────────

    [Fact]
    public async Task PendingCancellableTask_OffersRunNowAndPendingCancel_NoDelete_CancelFiresOnCancelPending()
    {
        PersistedTask task = BuildTask(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Pending
        );
        PersistedTask? cancelPendingCalled = null;
        PersistedTask? deleteCalled = null;
        IRenderedComponent<TaskTable> table = RenderWith(
            task,
            onCancelPending: t => cancelPendingCalled = t,
            onDelete: t => deleteCalled = t
        );

        IElement row = OnlyRow(table);
        Assert.Contains("Pending", row.TextContent);
        Assert.True(RowHasIcon(row, PlayArrowIcon));
        Assert.True(RowHasIcon(row, CancelIcon));
        // A pending row never offers delete: it is pulled out via the pending cancel instead.
        Assert.False(RowHasIcon(row, DeleteIcon));

        IElement cancelButton = FindButtonByTitle(row, "Cancel pending task");
        Assert.False(IsDisabled(cancelButton));
        await table.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        Assert.Same(task, cancelPendingCalled);
        Assert.Null(deleteCalled);
    }

    [Fact]
    public async Task PendingDeleteTask_OffersRunNowAndPendingCancel_FiresOnCancelPending()
    {
        // DeleteMangaTask allows pending cancellation (only the running deletion is
        // non-cancellable): the pending row keeps Run Now and gains the pending Cancel.
        PersistedTask task = BuildTask(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            PersistedTaskStatus.Pending
        );
        PersistedTask? cancelPendingCalled = null;
        PersistedTask? deleteCalled = null;
        IRenderedComponent<TaskTable> table = RenderWith(
            task,
            onCancelPending: t => cancelPendingCalled = t,
            onDelete: t => deleteCalled = t
        );

        IElement row = OnlyRow(table);
        Assert.Contains("Pending", row.TextContent);
        Assert.True(RowHasIcon(row, PlayArrowIcon));
        Assert.True(RowHasIcon(row, CancelIcon));
        // A pending row never offers delete: it is pulled out via the pending cancel instead.
        Assert.False(RowHasIcon(row, DeleteIcon));

        IElement cancelButton = FindButtonByTitle(row, "Cancel pending task");
        Assert.False(IsDisabled(cancelButton));
        await table.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        Assert.Same(task, cancelPendingCalled);
        Assert.Null(deleteCalled);
    }

    [Fact]
    public async Task PendingNonCancellableTask_OffersNoCancelAndNoDelete()
    {
        // A task type whose payload refuses pending cancellation keeps only Run Now.
        PersistedTask task = BuildTask(
            new LoggingTask { Message = "log me", CanCancelPending = false },
            PersistedTaskStatus.Pending
        );
        IRenderedComponent<TaskTable> table = RenderWith(task);

        IElement row = OnlyRow(table);
        Assert.True(RowHasIcon(row, PlayArrowIcon));
        Assert.False(RowHasIcon(row, CancelIcon));
        Assert.Empty(row.QuerySelectorAll("button[title='Cancel pending task']"));
        Assert.False(RowHasIcon(row, DeleteIcon));
    }

    // ──────────────────────────── processing rows ────────────────────────

    [Fact]
    public async Task ProcessingCancellableTask_OffersEnabledCancel_FiresOnCancel_NoDelete()
    {
        PersistedTask task = BuildTask(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Processing
        );
        PersistedTask? cancelCalled = null;
        PersistedTask? deleteCalled = null;
        IRenderedComponent<TaskTable> table = RenderWith(
            task,
            onCancel: t => cancelCalled = t,
            onDelete: t => deleteCalled = t
        );

        IElement row = OnlyRow(table);
        Assert.Contains("Processing", row.TextContent);
        IElement cancelButton = row.QuerySelectorAll("button")
            .Single(b => b.InnerHtml.Contains("M12 2C6.47", StringComparison.Ordinal));
        Assert.False(IsDisabled(cancelButton));
        Assert.False(RowHasIcon(row, DeleteIcon));

        await table.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        Assert.Same(task, cancelCalled);
        Assert.Null(deleteCalled);
    }

    [Fact]
    public async Task ProcessingCancellationRequested_ShowsDisabledCancelWithCancellingStatus()
    {
        RenameMangaTask data = new(1, "New Title", true, "operation-1");
        Assert.True(data.Progress.TryRequestCancellation());
        PersistedTask task = BuildTask(data, PersistedTaskStatus.Processing);
        PersistedTask? cancelCalled = null;
        IRenderedComponent<TaskTable> table = RenderWith(task, onCancel: t => cancelCalled = t);

        IElement row = OnlyRow(table);
        IElement cancelButton = FindButtonByTitle(row, "Cancelling…");
        Assert.Contains(CancelIcon, cancelButton.InnerHtml, StringComparison.Ordinal);
        Assert.True(IsDisabled(cancelButton));
        Assert.False(RowHasIcon(row, DeleteIcon));
        Assert.Null(cancelCalled);
    }

    [Fact]
    public async Task ProcessingFinalizing_HidesCancel_ShowsFinalizingStatus()
    {
        RenameMangaTask data = new(1, "New Title", true, "operation-1");
        Assert.True(data.Progress.TryEnterNonCancellablePhase());
        PersistedTask task = BuildTask(data, PersistedTaskStatus.Processing);
        IRenderedComponent<TaskTable> table = RenderWith(task);

        IElement row = OnlyRow(table);
        Assert.Contains("Finalizing…", row.TextContent);
        Assert.False(RowHasIcon(row, CancelIcon));
        Assert.False(RowHasIcon(row, DeleteIcon));
    }

    [Fact]
    public async Task ProcessingNonCancellableTask_ShowsNotCancellableStatus_NoCancelNoDelete()
    {
        // DeleteMangaTask refuses running cancellation as well.
        PersistedTask task = BuildTask(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            PersistedTaskStatus.Processing
        );
        IRenderedComponent<TaskTable> table = RenderWith(task);

        IElement row = OnlyRow(table);
        Assert.Contains("Not cancellable", row.TextContent);
        Assert.False(RowHasIcon(row, CancelIcon));
        Assert.False(RowHasIcon(row, DeleteIcon));
    }

    // ───────────────────────────── terminal rows ─────────────────────────

    [Fact]
    public async Task FailedTask_Retryable_OffersRetryButNoDelete_RetryWired()
    {
        // RenameMangaTask.RetryFor is 2: a Failed row with retry budget left will run again, so
        // the table must keep it retryable and must not offer its deletion.
        PersistedTask task = BuildTask(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Failed,
            retryCount: 0
        );
        PersistedTask? retryCalled = null;
        PersistedTask? deleteCalled = null;
        IRenderedComponent<TaskTable> table = RenderWith(
            task,
            onDelete: t => deleteCalled = t,
            onRetryFailed: t => retryCalled = t
        );

        IElement row = OnlyRow(table);
        Assert.Contains("Failed", row.TextContent);
        Assert.True(RowHasIcon(row, RefreshIcon));
        Assert.False(RowHasIcon(row, DeleteIcon));
        Assert.False(RowHasIcon(row, CancelIcon));

        IElement retryButton = row.QuerySelectorAll("button")
            .First(b => b.InnerHtml.Contains(RefreshIcon, StringComparison.Ordinal));
        await table.InvokeAsync(() => retryButton.Click(new MouseEventArgs()));
        Assert.Same(task, retryCalled);
        Assert.Null(deleteCalled);
    }

    [Fact]
    public async Task FailedTask_RetryExhausted_OffersRetryAndDelete_BothWired()
    {
        // RetryCount 2 exhausts RenameMangaTask's budget: the row will never run again, so both
        // Retry and Delete are offered and wired.
        PersistedTask task = BuildTask(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Failed,
            retryCount: 2
        );
        PersistedTask? retryCalled = null;
        PersistedTask? deleteCalled = null;
        IRenderedComponent<TaskTable> table = RenderWith(
            task,
            onDelete: t => deleteCalled = t,
            onRetryFailed: t => retryCalled = t
        );

        IElement row = OnlyRow(table);
        Assert.Contains("Failed", row.TextContent);
        Assert.True(RowHasIcon(row, RefreshIcon));
        Assert.True(RowHasIcon(row, DeleteIcon));
        Assert.False(RowHasIcon(row, CancelIcon));

        IElement retryButton = row.QuerySelectorAll("button")
            .First(b => b.InnerHtml.Contains(RefreshIcon, StringComparison.Ordinal));
        await table.InvokeAsync(() => retryButton.Click(new MouseEventArgs()));
        Assert.Same(task, retryCalled);

        // Re-find: the click re-rendered the table.
        IElement deleteButton = OnlyRow(table)
            .QuerySelectorAll("button")
            .First(b => b.InnerHtml.Contains(DeleteIcon, StringComparison.Ordinal));
        await table.InvokeAsync(() => deleteButton.Click(new MouseEventArgs()));
        Assert.Same(task, deleteCalled);
    }

    [Fact]
    public async Task CompletedTask_OffersDeleteOnly_WiredToDelete()
    {
        PersistedTask task = BuildTask(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Completed
        );
        PersistedTask? deleteCalled = null;
        IRenderedComponent<TaskTable> table = RenderWith(task, onDelete: t => deleteCalled = t);

        IElement row = OnlyRow(table);
        Assert.Contains("Completed", row.TextContent);
        Assert.True(RowHasIcon(row, DeleteIcon));
        Assert.False(RowHasIcon(row, RefreshIcon));
        Assert.False(RowHasIcon(row, CancelIcon));
        Assert.False(RowHasIcon(row, PlayArrowIcon));

        IElement deleteButton = row.QuerySelectorAll("button")
            .First(b => b.InnerHtml.Contains(DeleteIcon, StringComparison.Ordinal));
        await table.InvokeAsync(() => deleteButton.Click(new MouseEventArgs()));
        Assert.Same(task, deleteCalled);
    }

    [Fact]
    public async Task CanceledTask_OffersRetryAndDelete()
    {
        PersistedTask task = BuildTask(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Canceled
        );
        IRenderedComponent<TaskTable> table = RenderWith(task);

        IElement row = OnlyRow(table);
        Assert.Contains("Canceled", row.TextContent);
        Assert.True(RowHasIcon(row, RefreshIcon));
        Assert.True(RowHasIcon(row, DeleteIcon));
        Assert.False(RowHasIcon(row, CancelIcon));
    }
}

/// <summary>
/// The tasks page handlers over a real <see cref="TaskQueue" /> and <see cref="TaskRegistry" />
/// (the queue's API is not virtual, so the page's injected concrete queue cannot be substituted):
/// the pending-cancel outcomes the real queue reports from the database, the refused running
/// cancel, the clear-failed/clear-completed filters and the terminal-row delete.
/// </summary>
public class TaskQueuesCancelPolicyTests : BunitContext
{
    private TestDatabaseHelper.TestDbContext _testDb = null!;
    private LiveTaskHost _host = null!;
    private ISnackbar _snackbar = null!;

    public TaskQueuesCancelPolicyTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _host = new LiveTaskHost(_testDb);
        _snackbar = Substitute.For<ISnackbar>();

        _host.Register(Services);
        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(Substitute.For<ILogger<TaskQueues>>());
        Services.AddSingleton(Substitute.For<ILogger<TaskTable>>());
        Services.AddSingleton(_snackbar);
        // A neutral midday clock on a schedule that is never quiet: the badge stays away and the
        // page's refresh timer is fully manual.
        Services.AddSingleton(
            new ManualTimeProvider(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero))
        );
        Services.AddSingleton<IQuietHoursGate>(_ => new QuietHoursGate(
            Options.Create(new QuietHoursConfig { Enabled = false }),
            TimeProvider.System
        ));

        var describer = Substitute.For<ITaskDescriber<BaseTask>>();
        describer
            .GetTitleAsync(Arg.Any<BaseTask>())
            .Returns(ci =>
            {
                BaseTask task = (BaseTask)ci[0];
                return Task.FromResult(
                    task is RenameMangaTask rename
                        ? $"Rename:{rename.OperationId}"
                        : task.GetType().Name
                );
            });
        var factory = Substitute.For<ITaskDescriberFactory>();
        factory.GetDescriber(Arg.Any<BaseTask>()).Returns(describer);
        Services.AddSingleton(factory);

        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("mudPopover.initialize").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.connect").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.updatekey").SetVoidResult();
        JSInterop.SetupVoid("mudScrollManager.lockScroll").SetVoidResult();
        JSInterop.SetupVoid("mudScrollListener.listenForScroll").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.focusFirst").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.focusLast").SetVoidResult();
    }

    // ─────────────────────────── render helpers ──────────────────────────

    private async Task<IRenderedComponent<TaskQueues>> RenderPageAsync()
    {
        await _host.StartAsync(Xunit.TestContext.Current.CancellationToken);
        IRenderedComponent<TaskQueues> page = Render<TaskQueues>();
        return page;
    }

    private static void WaitForRow(
        IRenderedComponent<TaskQueues> page,
        string title,
        bool expected = true
    )
    {
        page.WaitForAssertion(
            () =>
            {
                bool present = page.FindAll(
                        "[data-testid^='orphan-task-card-'], [data-testid^='active-job-card-']"
                    )
                    .Any(card => card.TextContent.Contains(title, StringComparison.Ordinal));
                Assert.Equal(expected, present);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    private static IElement FindRow(IRenderedComponent<TaskQueues> page, string title) =>
        page.FindAll("[data-testid^='orphan-task-card-'], [data-testid^='active-job-card-']")
            .First(card => card.TextContent.Contains(title, StringComparison.Ordinal));

    private static IElement FindToolbarButton(IRenderedComponent<TaskQueues> page, string text) =>
        page.FindAll("button").First(b => b.TextContent.Contains(text, StringComparison.Ordinal));

    private const string DeleteIcon = "M6 19c0";

    // ─────────────────────── pending-cancel outcomes ─────────────────────

    [Fact]
    public async Task TasksPage_PendingCancelRemoved_ShowsSuccessSnackbar_AndRemovesRow()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        PersistedTask seeded = await _host.SeedTaskAsync(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Pending,
            ct
        );
        IRenderedComponent<TaskQueues> page = await RenderPageAsync();
        WaitForRow(page, "Rename:operation-1");

        IElement cancelButton = FindRow(page, "Rename:operation-1")
            .QuerySelectorAll("button")
            .First(b => b.TextContent.Contains("Cancel", StringComparison.Ordinal));
        await page.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        // The real queue deleted the pending row: success snackbar, and the registry's removal
        // event reloads the table until the row is gone. The click handler is fire-and-forget,
        // so every assertion waits.
        page.WaitForAssertion(
            () =>
                _snackbar
                    .Received(1)
                    .Add("Pending task cancelled and removed from the queue", Severity.Success),
            TimeSpan.FromSeconds(10)
        );
        WaitForRow(page, "Rename:operation-1", expected: false);

        await using ApplicationDbContext verifyContext = _testDb.CreateContext();
        Assert.Equal(0, await verifyContext.PersistedTasks.CountAsync(t => t.Id == seeded.Id, ct));
    }

    [Fact]
    public async Task TasksPage_PendingCancelNotPending_WarnsAndKeepsRow()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        PersistedTask seeded = await _host.SeedTaskAsync(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Pending,
            ct
        );
        IRenderedComponent<TaskQueues> page = await RenderPageAsync();
        WaitForRow(page, "Rename:operation-1");

        // The row is claimed behind the page's back: the registry snapshot still shows it
        // pending, but the queue's database recheck refuses the cancel.
        await _host.SetTaskStatusAsync(seeded.Id, PersistedTaskStatus.Processing, ct);

        IElement cancelButton = FindRow(page, "Rename:operation-1")
            .QuerySelectorAll("button")
            .First(b => b.TextContent.Contains("Cancel", StringComparison.Ordinal));
        await page.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        // The tasks page words the NotPending outcome shortly and warns instead of failing.
        page.WaitForAssertion(
            () =>
                _snackbar
                    .Received(1)
                    .Add(
                        "The task is no longer pending; it may have started or already finished",
                        Severity.Warning
                    ),
            TimeSpan.FromSeconds(10)
        );
        WaitForRow(page, "Rename:operation-1");
    }

    [Fact]
    public async Task TasksPage_PendingCancelNotFound_Warns()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        PersistedTask seeded = await _host.SeedTaskAsync(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Pending,
            ct
        );
        IRenderedComponent<TaskQueues> page = await RenderPageAsync();
        WaitForRow(page, "Rename:operation-1");

        // The row disappears from the database without a queue event, so the rendered row
        // remains while the queue reports NotFound.
        CancellationToken dbDeleteToken = Xunit.TestContext.Current.CancellationToken;
        await Task.Run(
            async () =>
            {
                await using ApplicationDbContext backendContext = _testDb.CreateContext();
                PersistedTask row = await backendContext
                    .PersistedTasks.SingleAsync(t => t.Id == seeded.Id, dbDeleteToken)
                    .ConfigureAwait(false);
                backendContext.PersistedTasks.Remove(row);
                await backendContext.SaveChangesAsync(dbDeleteToken).ConfigureAwait(false);
            },
            dbDeleteToken
        );

        IElement cancelButton = FindRow(page, "Rename:operation-1")
            .QuerySelectorAll("button")
            .First(b => b.TextContent.Contains("Cancel", StringComparison.Ordinal));
        await page.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
                _snackbar
                    .Received(1)
                    .Add("The task no longer exists in the queue", Severity.Warning),
            TimeSpan.FromSeconds(10)
        );
        WaitForRow(page, "Rename:operation-1");
    }

    // ─────────────────────────── running cancel ──────────────────────────

    [Fact]
    public async Task TasksPage_RunningCancelRefused_WarnsWithCancelRunningError()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        // Start the registry (running startup reconciliation) before seeding a live Processing row,
        // since startup reconciliation legitimately resets stranded Processing rows back to Pending.
        IRenderedComponent<TaskQueues> page = await RenderPageAsync();
        PersistedTask seeded = await _host.SeedTaskAsync(
            new RenameMangaTask(1, "New Title", true, "operation-1"),
            PersistedTaskStatus.Processing,
            ct
        );
        await TaskQueueUiTestSupport.NotifyTaskChangedAsync(_host.Registry, seeded);
        TaskQueueUiTestSupport.FlushRegistry(_host.Registry);
        WaitForRow(page, "Rename:operation-1");

        // The processor substitute refuses the cancel (its default): the page must warn instead
        // of passing the refusal silently.
        IElement cancelButton = FindRow(page, "Rename:operation-1")
            .QuerySelectorAll("button")
            .First(b => b.InnerHtml.Contains("M12 2C6.47", StringComparison.Ordinal));
        Assert.False(IsDisabled(cancelButton));
        await page.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        page.WaitForAssertion(
            () =>
                _snackbar
                    .Received(1)
                    .Add(
                        "The cancel request was not accepted; the task may have finished or entered a non-cancellable phase",
                        Severity.Warning
                    ),
            TimeSpan.FromSeconds(10)
        );
        WaitForRow(page, "Rename:operation-1");
    }

    // ─────────────────────────── clear filters ───────────────────────────

    private async Task<(PersistedTask Completed, PersistedTask Failed)> SeedMixedQueueAsync()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        PersistedTask completed = await _host.SeedTaskAsync(
            new RenameMangaTask(1, "Done Title", true, "done"),
            PersistedTaskStatus.Completed,
            ct
        );
        PersistedTask failedDeletion = await _host.SeedTaskAsync(
            new DeleteMangaTask(1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            PersistedTaskStatus.Failed,
            ct
        );
        // DeleteMangaTask's retry budget is 5: exhaust it so the failed row is removable. A
        // retryable Failed row is kept by Clear Failed (see the skipped-retryable test).
        await SetRetryCountAsync(failedDeletion.Id, 5, ct);
        failedDeletion.RetryCount = 5;
        await _host.SeedTaskAsync(
            new RenameMangaTask(1, "Pend Title", true, "pend"),
            PersistedTaskStatus.Pending,
            ct
        );
        await _host.SeedTaskAsync(
            new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }]),
            PersistedTaskStatus.Processing,
            ct
        );
        return (completed, failedDeletion);
    }

    /// <summary>
    ///     Publishes terminal rows into the registry after <c>StartAsync</c>: startup only loads
    ///     <see cref="PersistedTaskStatus.Pending" /> and <see cref="PersistedTaskStatus.Processing" />
    ///     rows, while terminal tasks completed during the session remain visible in the table until
    ///     cleared or deleted.
    /// </summary>
    private async Task NotifyTerminalTasksAsync(params PersistedTask[] tasks)
    {
        foreach (PersistedTask task in tasks)
        {
            await TaskQueueUiTestSupport.NotifyTaskChangedAsync(_host.Registry, task);
        }
        TaskQueueUiTestSupport.FlushRegistry(_host.Registry);
    }

    private async Task SetRetryCountAsync(int taskId, int retryCount, CancellationToken ct)
    {
        await using ApplicationDbContext context = _testDb.CreateContext();
        PersistedTask? row = await context.PersistedTasks.FirstOrDefaultAsync(
            t => t.Id == taskId,
            ct
        );
        Assert.NotNull(row);
        row!.RetryCount = retryCount;
        await context.SaveChangesAsync(ct);
    }

    [Fact]
    public async Task TasksPage_ClearFailed_RemovesOnlyTheFailedRow()
    {
        (PersistedTask completed, PersistedTask failed) = await SeedMixedQueueAsync();
        IRenderedComponent<TaskQueues> page = await RenderPageAsync();
        await NotifyTerminalTasksAsync(completed, failed);
        WaitForRow(page, "DeleteMangaTask");
        WaitForRow(page, "Rename:pend");
        WaitForRow(page, "MergeMangaTask");

        await page.InvokeAsync(() =>
            FindToolbarButton(page, "ClearFailed").Click(new MouseEventArgs())
        );

        // Only the terminal failed row is removed; pending and processing rows stay.
        WaitForRow(page, "DeleteMangaTask", expected: false);
        WaitForRow(page, "Rename:pend");
        WaitForRow(page, "MergeMangaTask");

        // Every failed row was removable, so no skipped-retryable warning may fire.
        _snackbar.DidNotReceive().Add(Arg.Any<string>(), Severity.Warning);
    }

    [Fact]
    public async Task TasksPage_ClearFailed_KeepsRetryableFailedRow_AndWarnsAboutSkippedRows()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        // RenameMangaTask.RetryFor is 2 and RetryCount is 0: the failed row will run again, so
        // Clear Failed must keep it (row, memory and database) and warn about the skipped row.
        PersistedTask seeded = await _host.SeedTaskAsync(
            new RenameMangaTask(1, "Retry Title", true, "retry"),
            PersistedTaskStatus.Failed,
            ct
        );
        IRenderedComponent<TaskQueues> page = await RenderPageAsync();
        await NotifyTerminalTasksAsync(seeded);
        WaitForRow(page, "Rename:retry");

        await page.InvokeAsync(() =>
            FindToolbarButton(page, "ClearFailed").Click(new MouseEventArgs())
        );

        WaitForRow(page, "Rename:retry");
        page.WaitForAssertion(
            () =>
                // MockStringLocalizer falls back to the key itself for untranslated entries.
                _snackbar.Received(1).Add("ClearFailed_SkippedRetryable", Severity.Warning),
            TimeSpan.FromSeconds(10)
        );
        await using ApplicationDbContext verifyContext = _testDb.CreateContext();
        Assert.Equal(1, await verifyContext.PersistedTasks.CountAsync(t => t.Id == seeded.Id, ct));
    }

    [Fact]
    public async Task TasksPage_ClearCompleted_RemovesOnlyTheCompletedRow()
    {
        (PersistedTask completed, PersistedTask failed) = await SeedMixedQueueAsync();
        IRenderedComponent<TaskQueues> page = await RenderPageAsync();
        await NotifyTerminalTasksAsync(completed, failed);
        WaitForRow(page, "DeleteMangaTask");
        WaitForRow(page, "Rename:pend");
        WaitForRow(page, "MergeMangaTask");

        await page.InvokeAsync(() =>
            FindToolbarButton(page, "ClearCompleted").Click(new MouseEventArgs())
        );

        page.WaitForAssertion(
            () =>
            {
                using ApplicationDbContext verifyContext = _testDb.CreateContext();
                Assert.Equal(0, verifyContext.PersistedTasks.Count(t => t.Id == completed.Id));
            },
            TimeSpan.FromSeconds(10)
        );
        WaitForRow(page, "DeleteMangaTask");
        WaitForRow(page, "Rename:pend");
        WaitForRow(page, "MergeMangaTask");
    }

    // ─────────────────────────── terminal delete ─────────────────────────

    [Fact]
    public async Task TasksPage_DeleteOnTerminalRow_RemovesRowThroughTheQueue()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        PersistedTask seeded = await _host.SeedTaskAsync(
            new RenameMangaTask(1, "Done Title", true, "done"),
            PersistedTaskStatus.Completed,
            ct
        );
        IRenderedComponent<TaskQueues> page = await RenderPageAsync();
        await NotifyTerminalTasksAsync(seeded);
        page.WaitForAssertion(
            () => Assert.False(IsDisabled(FindToolbarButton(page, "ClearCompleted"))),
            TimeSpan.FromSeconds(10)
        );

        await page.InvokeAsync(() =>
            FindToolbarButton(page, "ClearCompleted").Click(new MouseEventArgs())
        );

        // The real RemoveTasksAsync deleted the terminal row.
        page.WaitForAssertion(
            () =>
            {
                using ApplicationDbContext verifyContext = _testDb.CreateContext();
                Assert.Equal(0, verifyContext.PersistedTasks.Count(t => t.Id == seeded.Id));
            },
            TimeSpan.FromSeconds(10)
        );
    }

    private static bool IsDisabled(IElement button) =>
        button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled");

    protected override async ValueTask DisposeAsyncCore()
    {
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);

        if (_host is not null)
        {
            LiveTaskHost host = _host;
            _host = null!;
            await host.DisposeAsync().ConfigureAwait(false);
        }
        if (_testDb is not null)
        {
            TestDatabaseHelper.TestDbContext testDb = _testDb;
            _testDb = null!;
            await testDb.DisposeAsync().ConfigureAwait(false);
        }
    }
}
