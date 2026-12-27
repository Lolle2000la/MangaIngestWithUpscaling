using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

/// <summary>
/// The delete dialog no longer deletes anything itself: it queues one <see cref="DeleteMangaTask" />
/// per selected manga and closes, while the task queue owns the deletion (marker, retries, file
/// cleanup). These tests pin the dialog's half of that contract: the queued payloads, the outcome
/// snackbars, the double-click guard and the close results — including that the manga rows are NOT
/// removed from the database at dialog time.
/// </summary>
public class DeleteDialogsTests : BunitContext
{
    private readonly ITaskQueue _taskQueue = Substitute.For<ITaskQueue>();
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();
    private readonly RecordingLogger<DeleteMangasDialog> _mangasLogger = new();
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _dbContext;

    public DeleteDialogsTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;
        Services.AddMudServices();
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();
        Services.RemoveAll<ISnackbar>();
        Services.AddSingleton(_snackbar);
        Services.AddLogging();
        Services.AddSingleton<ILogger<DeleteMangasDialog>>(_mangasLogger);
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(_taskQueue);
        Services.AddSingleton(_dbContext);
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
        JSInterop.Setup<bool>("mudElementRef.focusFirst").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.focusLast").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.saveFocus").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.restoreFocus").SetResult(true);
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_EnqueuesOneTaskPerMangaWithCheckboxFlags_AndLeavesRowsInPlace()
    {
        (Library library, Manga first, Manga second) = await SeedMangasAsync();

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog> { { x => x.Mangas, new[] { first, second } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        IReadOnlyList<IRenderedComponent<MudCheckBox<bool>>> checkboxes = provider.FindComponents<
            MudCheckBox<bool>
        >();
        await provider.InvokeAsync(async () =>
        {
            await checkboxes[0].Instance.ValueChanged.InvokeAsync(true);
            await checkboxes[1].Instance.ValueChanged.InvokeAsync(true);
        });
        await ClickDeleteAsync(provider);

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.True(Assert.IsType<bool>(result.Data));

        _ = _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<DeleteMangaTask>(t =>
                    t.MangaId == first.Id && t.DeleteOriginalFiles && t.DeleteUpscaledFiles
                )
            );
        _ = _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<DeleteMangaTask>(t =>
                    t.MangaId == second.Id && t.DeleteOriginalFiles && t.DeleteUpscaledFiles
                )
            );
        _snackbar
            .Received(1)
            .Add("Added the deletion of 2 mangas to the task queue.", Severity.Info);
        provider.WaitForAssertion(() => Assert.Empty(provider.FindAll("button")));

        // The dialog only queues: the rows must still be in the database when it closes.
        Assert.Equal(2, await _dbContext.MangaSeries.CountAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_SingleMangaUsesQueuedSingleSnackbarAndDefaultFlags()
    {
        (Library _, Manga manga, _) = await SeedMangasAsync();

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog> { { x => x.Mangas, new[] { manga } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        await ClickDeleteAsync(provider);

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.True(Assert.IsType<bool>(result.Data));

        _ = _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<DeleteMangaTask>(t =>
                    t.MangaId == manga.Id && !t.DeleteOriginalFiles && !t.DeleteUpscaledFiles
                )
            );
        _snackbar
            .Received(1)
            .Add("Added the deletion of manga 'First Manga' to the task queue.", Severity.Info);
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenEnqueueThrows_ReportsErrorAndClosesNotOk()
    {
        (Library _, Manga manga, _) = await SeedMangasAsync();
        _taskQueue
            .EnqueueAsync(Arg.Any<DeleteMangaTask>())
            .Returns(call => Task.FromException(new InvalidOperationException("queue boom")));

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog> { { x => x.Mangas, new[] { manga } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        await ClickDeleteAsync(provider);

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.False(Assert.IsType<bool>(result.Data));
        provider.WaitForAssertion(() => Assert.Empty(provider.FindComponents<MudButton>()));
        _snackbar
            .Received(1)
            .Add("Error: the deletion could not be queued: queue boom", Severity.Error);
        Assert.Contains(_mangasLogger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message == "Failed to queue deletions for mangas"
        );

        // A refused enqueue must not half-delete: the row is still there.
        Assert.NotNull(
            await _dbContext.MangaSeries.SingleOrDefaultAsync(
                m => m.Id == manga.Id,
                CancellationToken.None
            )
        );
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_DoubleClickEnqueuesOnceAndDisablesButtons()
    {
        (Library _, Manga manga, _) = await SeedMangasAsync();
        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _taskQueue
            .EnqueueAsync(Arg.Any<DeleteMangaTask>())
            .Returns(call =>
            {
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog> { { x => x.Mangas, new[] { manga } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        try
        {
            IRenderedComponent<MudButton> deleteButton = provider
                .FindComponents<MudButton>()
                .First(button => button.Markup.Contains("Delete"));
            await provider.InvokeAsync(() =>
            {
                _ = deleteButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
                _ = deleteButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
            });

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            provider.WaitForAssertion(() =>
            {
                IRenderedComponent<MudButton> cancelButton = provider
                    .FindComponents<MudButton>()
                    .First(button => button.Markup.Contains("Cancel"));
                Assert.Contains("disabled", deleteButton.Markup);
                Assert.Contains("disabled", cancelButton.Markup);
            });

            release.TrySetResult();

            DialogResult? result = await dialog.Result.WaitAsync(
                TimeSpan.FromSeconds(5),
                CancellationToken.None
            );
            Assert.NotNull(result);
            Assert.False(result.Canceled);
            Assert.True(Assert.IsType<bool>(result.Data));
            provider.WaitForAssertion(() => Assert.Empty(provider.FindComponents<MudButton>()));
            _ = _taskQueue.Received(1).EnqueueAsync(Arg.Any<DeleteMangaTask>());
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task DeleteMangasDialog_DeclaresNonDismissibleDefaultOptionsAndCancelStillCloses()
    {
        (Library _, Manga manga, _) = await SeedMangasAsync();

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog> { { x => x.Mangas, new[] { manga } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        MudDialog mudDialog = provider.FindComponents<MudDialog>().Single().Instance;
        Assert.NotNull(mudDialog.Options);
        Assert.False(mudDialog.Options.BackdropClick ?? true);
        Assert.False(mudDialog.Options.CloseOnEscapeKey ?? true);
        Assert.False(mudDialog.Options.CloseOnNavigation ?? true);
        Assert.False(mudDialog.Options.CloseButton ?? true);

        await provider.InvokeAsync(() =>
            provider
                .FindAll("button")
                .First(button => button.TextContent.Trim() == "Cancel")
                .Click(new MouseEventArgs())
        );
        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.True(result.Canceled);

        // Cancel must not queue anything.
        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<DeleteMangaTask>());
    }

    [Fact]
    public void NonDismissibleDialogOptions_DefaultAndCreateDisableEveryDismissal()
    {
        foreach (
            DialogOptions options in new[]
            {
                NonDismissibleDialogOptions.Default,
                NonDismissibleDialogOptions.Create(),
            }
        )
        {
            Assert.False(options.BackdropClick ?? true);
            Assert.False(options.CloseOnEscapeKey ?? true);
            Assert.False(options.CloseOnNavigation ?? true);
            Assert.False(options.CloseButton ?? true);
        }

        Assert.Equal(NonDismissibleDialogOptions.Default, NonDismissibleDialogOptions.Create());
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        // Run the whole teardown on the thread pool: bUnit's service-provider disposal (which
        // disposes the shared ApplicationDbContext) and the database drop both resume async
        // continuations, and resuming them on the renderer's synchronization context can deadlock.
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);

        TestDatabaseHelper.TestDbContext testDb = _testDb;
        await testDb.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<(Library Library, Manga First, Manga Second)> SeedMangasAsync()
    {
        Library library = CreateLibrary();
        Manga first = CreateManga(library, 1, "First Manga");
        Manga second = CreateManga(library, 2, "Second Manga");
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(first);
        _dbContext.MangaSeries.Add(second);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return (library, first, second);
    }

    private static Task ClickDeleteAsync(IRenderedComponent<MudDialogProvider> provider) =>
        provider.InvokeAsync(() =>
            provider
                .FindAll("button")
                .First(button => button.TextContent.Contains("Delete"))
                .Click()
        );

    private static Library CreateLibrary() =>
        new()
        {
            Id = 1,
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
        };

    private static Manga CreateManga(Library library, int id, string title) =>
        new()
        {
            Id = id,
            PrimaryTitle = title,
            Library = library,
            LibraryId = library.Id,
        };

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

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
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
