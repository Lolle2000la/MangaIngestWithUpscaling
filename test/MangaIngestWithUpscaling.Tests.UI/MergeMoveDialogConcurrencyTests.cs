using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.MangaManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class MergeMoveDialogConcurrencyTests : BunitContext
{
    private readonly IMangaMerger _merger = Substitute.For<IMangaMerger>();
    private readonly IMangaLibraryMover _mover = Substitute.For<IMangaLibraryMover>();
    private readonly ITaskQueue _taskQueue = Substitute.For<ITaskQueue>();
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();
    private readonly RecordingLogger<MergeMangaDialog> _mergeLogger = new();
    private readonly RecordingLogger<MoveMangasToLibraryDialog> _moveLogger = new();
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _dbContext;

    public MergeMoveDialogConcurrencyTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        Services.AddMudServices();
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();
        Services.RemoveAll<ISnackbar>();
        Services.AddSingleton(_snackbar);
        Services.AddLogging();
        Services.AddSingleton<ILogger<MergeMangaDialog>>(_mergeLogger);
        Services.AddSingleton<ILogger<MoveMangasToLibraryDialog>>(_moveLogger);
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(_merger);
        Services.AddSingleton(_mover);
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
    public async Task MergeMangaDialog_Submit_EnqueuesMergeTaskOnceAndDisablesButtons()
    {
        Manga primary = CreateManga(1, "Primary");
        Manga other = CreateManga(2, "Other");
        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _taskQueue
            .EnqueueAsync(Arg.Any<MergeMangaTask>())
            .Returns(call =>
            {
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<MergeMangaDialog>(
            null,
            new DialogParameters<MergeMangaDialog>
            {
                {
                    x => x.Mangas,
                    new List<Manga> { primary, other }
                },
            }
        );
        provider.WaitForAssertion(() =>
            Assert.NotEmpty(provider.FindComponents<MudSelect<Manga>>())
        );
        await provider.InvokeAsync(() =>
            provider
                .FindComponents<MudSelect<Manga>>()
                .First()
                .Instance.ValueChanged.InvokeAsync(primary)
        );

        try
        {
            IRenderedComponent<MudButton> mergeButton = provider
                .FindComponents<MudButton>()
                .First(button => button.Markup.Contains("Merge"));
            await provider.InvokeAsync(() =>
            {
                _ = mergeButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
                _ = mergeButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
            });

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            provider.WaitForAssertion(() =>
            {
                IRenderedComponent<MudButton> cancelButton = provider
                    .FindComponents<MudButton>()
                    .First(button => button.Markup.Contains("Cancel"));
                Assert.Contains("disabled", mergeButton.Markup);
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

            // One merge task, primary first, every other selected manga merged into it. The
            // double click must not queue a second merge.
            _ = _taskQueue
                .Received(1)
                .EnqueueAsync(
                    Arg.Is<MergeMangaTask>(t =>
                        t.IntoMangaId == primary.Id && t.ToMerge.SequenceEqual(new[] { other.Id })
                    )
                );
            _snackbar
                .Received(1)
                .Add(
                    "Added the merge of 2 mangas into 'Primary' to the task queue.",
                    Severity.Info
                );
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task MergeMangaDialog_Submit_WhenEnqueueThrows_ReportsErrorAndClosesNotOk()
    {
        Manga primary = CreateManga(1, "Primary");
        Manga other = CreateManga(2, "Other");
        _taskQueue
            .EnqueueAsync(Arg.Any<MergeMangaTask>())
            .Returns(call => Task.FromException(new InvalidOperationException("merge boom")));

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<MergeMangaDialog>(
            null,
            new DialogParameters<MergeMangaDialog>
            {
                {
                    x => x.Mangas,
                    new List<Manga> { primary, other }
                },
            }
        );
        provider.WaitForAssertion(() =>
            Assert.NotEmpty(provider.FindComponents<MudSelect<Manga>>())
        );
        await provider.InvokeAsync(() =>
            provider
                .FindComponents<MudSelect<Manga>>()
                .First()
                .Instance.ValueChanged.InvokeAsync(primary)
        );

        IRenderedComponent<MudButton> mergeButton = provider
            .FindComponents<MudButton>()
            .First(button => button.Markup.Contains("Merge"));
        await provider.InvokeAsync(() =>
            mergeButton.Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.False(Assert.IsType<bool>(result.Data));
        _snackbar
            .Received(1)
            .Add("Error: the merge could not be queued: merge boom", Severity.Error);
        Assert.Contains(_mergeLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message == $"Failed to queue merge into {primary.Id}"
        );
    }

    [Fact]
    public async Task MoveMangasToLibraryDialog_Submit_DoubleClickRunsMoverOnceAndDisablesButtons()
    {
        await SeedLibraryAsync();
        Manga first = CreateManga(1, "First");
        Manga second = CreateManga(2, "Second");
        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _mover
            .MoveMangaAsync(Arg.Any<Manga>(), Arg.Any<Library>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<MoveMangasToLibraryDialog>(
            null,
            new DialogParameters<MoveMangasToLibraryDialog>
            {
                {
                    x => x.Mangas,
                    new List<Manga> { first, second }
                },
            }
        );
        WaitForSeededLibraryLoaded(provider);

        Library target = new() { Id = 99, Name = "Target Library" };
        await provider.InvokeAsync(() =>
            provider
                .FindComponents<MudSelect<Library>>()
                .First()
                .Instance.ValueChanged.InvokeAsync(target)
        );
        // Prove the dialog's async load has finished (_isLoading is false) and the selection has
        // rendered before clicking Submit directly through the component instance, which bypasses
        // the button's disabled attribute.
        WaitForMoveButtonEnabled(provider);

        try
        {
            IRenderedComponent<MudButton> moveButton = provider
                .FindComponents<MudButton>()
                .First(button => button.Markup.Contains("Button_Move"));
            await provider.InvokeAsync(() =>
            {
                _ = moveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
                _ = moveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
            });

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            provider.WaitForAssertion(() =>
            {
                IRenderedComponent<MudButton> cancelButton = provider
                    .FindComponents<MudButton>()
                    .First(button => button.Markup.Contains("Cancel"));
                Assert.Contains("disabled", moveButton.Markup);
                Assert.Contains("disabled", cancelButton.Markup);
                _mover.Received(1).MoveMangaAsync(first, target, Arg.Any<CancellationToken>());
                _mover
                    .DidNotReceive()
                    .MoveMangaAsync(second, Arg.Any<Library>(), Arg.Any<CancellationToken>());
            });

            release.TrySetResult(true);
            DialogResult? result = await dialog.Result.WaitAsync(
                TimeSpan.FromSeconds(5),
                CancellationToken.None
            );
            Assert.NotNull(result);
            Assert.False(result.Canceled);
            Assert.True(Assert.IsType<bool>(result.Data));
            provider.WaitForAssertion(() => Assert.Empty(provider.FindComponents<MudButton>()));
            _ = _mover.Received(1).MoveMangaAsync(first, target, Arg.Any<CancellationToken>());
            _ = _mover.Received(1).MoveMangaAsync(second, target, Arg.Any<CancellationToken>());
        }
        finally
        {
            release.TrySetResult(true);
        }
    }

    [Fact]
    public async Task MoveMangasToLibraryDialog_Submit_WhenMoverThrows_ReportsAndClosesNotOk()
    {
        await SeedLibraryAsync();
        Manga first = CreateManga(1, "First");
        Manga second = CreateManga(2, "Second");
        _mover
            .MoveMangaAsync(Arg.Any<Manga>(), Arg.Any<Library>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromException(new IOException("move boom")));

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<MoveMangasToLibraryDialog>(
            null,
            new DialogParameters<MoveMangasToLibraryDialog>
            {
                {
                    x => x.Mangas,
                    new List<Manga> { first, second }
                },
            }
        );
        WaitForSeededLibraryLoaded(provider);

        Library target = new() { Id = 99, Name = "Target Library" };
        await provider.InvokeAsync(() =>
            provider
                .FindComponents<MudSelect<Library>>()
                .First()
                .Instance.ValueChanged.InvokeAsync(target)
        );
        // Prove the dialog's async load has finished (_isLoading is false) and the selection has
        // rendered before clicking Submit directly through the component instance.
        WaitForMoveButtonEnabled(provider);

        IRenderedComponent<MudButton> moveButton = provider
            .FindComponents<MudButton>()
            .First(button => button.Markup.Contains("Button_Move"));
        await provider.InvokeAsync(() =>
            moveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.False(Assert.IsType<bool>(result.Data));
        _snackbar.Received(1).Add("Error_Moving", Severity.Error);
        Assert.Contains(_moveLogger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message == "Failed to move mangas to library 99"
        );
        _ = _mover.Received(1).MoveMangaAsync(first, target, Arg.Any<CancellationToken>());
        _ = _mover
            .DidNotReceive()
            .MoveMangaAsync(second, Arg.Any<Library>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MoveMangasToLibraryDialog_WhenLibraryLoadFails_ReportsErrorAndLeavesDialogUsable()
    {
        ApplicationDbContext brokenContext = _testDb.CreateContext();
        await brokenContext.DisposeAsync();
        Services.RemoveAll<ApplicationDbContext>();
        Services.AddSingleton(brokenContext);

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<MoveMangasToLibraryDialog>(
            null,
            new DialogParameters<MoveMangasToLibraryDialog>
            {
                {
                    x => x.Mangas,
                    new List<Manga> { CreateManga(1, "First") }
                },
            }
        );

        provider.WaitForAssertion(() =>
        {
            _snackbar.Received(1).Add("Error_Loading", Severity.Error);
            Assert.Contains(_moveLogger.Entries, entry =>
                entry.Level == LogLevel.Error
                && entry.Message == "Failed to load libraries for the move dialog."
            );
        });
        Assert.False(dialog.Result.IsCompleted);
        Assert.DoesNotContain(
            "disabled",
            provider.FindComponents<MudButton>().First(b => b.Markup.Contains("Cancel")).Markup
        );
    }

    [Fact]
    public async Task MoveMangasToLibraryDialog_WhileLibrariesLoading_SubmitIsIgnoredUntilLoadCompletes()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        var interceptor = new BlockingQueryInterceptor();
        await using InterceptingTestDatabase interceptedDb = InterceptingTestDatabase.Create(
            interceptor,
            interceptor.ReleaseAll
        );

        // Seed through the intercepted context so only the dialog's own Libraries query is gated.
        interceptedDb.Context.Libraries.Add(
            new Library
            {
                Name = "Target Library",
                IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
                NotUpscaledLibraryPath = "/test/library",
                UpscaledLibraryPath = "/test/upscaled",
                FilterRules = new List<LibraryFilterRule>(),
                RenameRules = new ObservableCollection<LibraryRenameRule>(),
            }
        );
        await interceptedDb.Context.SaveChangesAsync(ct);
        interceptedDb.Context.ChangeTracker.Clear();
        interceptor.ResetObservedQueries();
        Services.RemoveAll<ApplicationDbContext>();
        Services.AddSingleton(interceptedDb.Context);

        QueryGate librariesGate = interceptor.Block(IsLibrariesQuery);

        Manga first = CreateManga(1, "First");
        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int moverCalls = 0;
        _mover
            .MoveMangaAsync(Arg.Any<Manga>(), Arg.Any<Library>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Interlocked.Increment(ref moverCalls);
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<MoveMangasToLibraryDialog>(
            null,
            new DialogParameters<MoveMangasToLibraryDialog>
            {
                {
                    x => x.Mangas,
                    new List<Manga> { first }
                },
            }
        );

        try
        {
            await librariesGate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
            provider.WaitForAssertion(() =>
                Assert.NotEmpty(provider.FindComponents<MudSelect<Library>>())
            );

            // The libraries are still loading (_isLoading == true). Selecting and invoking Submit
            // directly bypasses the DOM disabled attribute; Submit must refuse on its own guard so
            // a move cannot start against a half-loaded dialog. This temporary selection only exists
            // to prove the guard rejects on _isLoading; the real selection is made after loading.
            Library loadingSelection = new() { Id = 99, Name = "Target" };
            await provider.InvokeAsync(() =>
                provider
                    .FindComponents<MudSelect<Library>>()
                    .First()
                    .Instance.ValueChanged.InvokeAsync(loadingSelection)
            );

            IRenderedComponent<MudButton> moveButton = provider
                .FindComponents<MudButton>()
                .First(button => button.Markup.Contains("Button_Move"));
            Assert.Contains("disabled", moveButton.Markup);

            await provider
                .InvokeAsync(() => moveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs()))
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.Equal(0, moverCalls);
            _ = _mover
                .DidNotReceive()
                .MoveMangaAsync(Arg.Any<Manga>(), Arg.Any<Library>(), Arg.Any<CancellationToken>());
            Assert.False(dialog.Result.IsCompleted);

            librariesGate.Release();
            WaitForSeededLibraryLoaded(provider);
            WaitForMoveButtonEnabled(provider);

            // Reselect the rendered seeded item so the test's selection is one the dialog can
            // actually produce; MudSelect only knows the loaded library.
            Library loadedItem = provider
                .FindComponents<MudSelectItem<Library>>()
                .First(item => item.Instance.Value?.Name == "Target Library")
                .Instance.Value!;
            await provider.InvokeAsync(() =>
                provider
                    .FindComponents<MudSelect<Library>>()
                    .First()
                    .Instance.ValueChanged.InvokeAsync(loadedItem)
            );
            WaitForMoveButtonEnabled(provider);

            moveButton = provider
                .FindComponents<MudButton>()
                .First(button => button.Markup.Contains("Button_Move"));
            await provider.InvokeAsync(() =>
            {
                // Submit awaits the blocked mover; release it below once it has started.
                _ = moveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
            });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            release.TrySetResult(true);

            DialogResult? result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.NotNull(result);
            Assert.False(result.Canceled);
            Assert.True(Assert.IsType<bool>(result.Data));
            Assert.Equal(1, moverCalls);
            _ = _mover.Received(1).MoveMangaAsync(first, loadedItem, Arg.Any<CancellationToken>());
        }
        finally
        {
            librariesGate.Release();
            release.TrySetResult(true);
        }
    }

    [Fact]
    public async Task MergeMangaDialog_DeclaresNonDismissibleDefaultOptions()
    {
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<MergeMangaDialog>(
            null,
            new DialogParameters<MergeMangaDialog>
            {
                {
                    x => x.Mangas,
                    new List<Manga> { CreateManga(1, "First"), CreateManga(2, "Second") }
                },
            }
        );
        provider.WaitForAssertion(() =>
            Assert.NotEmpty(provider.FindComponents<MudSelect<Manga>>())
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
    }

    [Fact]
    public async Task MoveMangasToLibraryDialog_DeclaresNonDismissibleDefaultOptions()
    {
        await SeedLibraryAsync();
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<MoveMangasToLibraryDialog>(
            null,
            new DialogParameters<MoveMangasToLibraryDialog>
            {
                {
                    x => x.Mangas,
                    new List<Manga> { CreateManga(1, "First") }
                },
            }
        );
        WaitForSeededLibraryLoaded(provider);

        MudDialog mudDialog = provider.FindComponents<MudDialog>().Single().Instance;
        Assert.NotNull(mudDialog.Options);
        Assert.False(mudDialog.Options.BackdropClick ?? true);
        Assert.False(mudDialog.Options.CloseOnEscapeKey ?? true);
        Assert.False(mudDialog.Options.CloseOnNavigation ?? true);
        Assert.False(mudDialog.Options.CloseButton ?? true);
    }

    private static bool IsLibrariesQuery(DbCommand command) =>
        command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
        && command.CommandText.Contains("Libraries", StringComparison.OrdinalIgnoreCase);

    private static void WaitForSeededLibraryLoaded(IRenderedComponent<MudDialogProvider> provider)
    {
        // MoveMangasToLibraryDialog loads libraries in OnInitializedAsync and Submit() returns early
        // while _isLoading is true. The select renders before the load completes, so readiness means
        // the seeded item itself has rendered, not merely that a MudSelect exists.
        provider.WaitForAssertion(
            () =>
            {
                IReadOnlyList<IRenderedComponent<MudSelectItem<Library>>> items =
                    provider.FindComponents<MudSelectItem<Library>>();
                Assert.Contains(items, item => item.Instance.Value?.Name == "Target Library");
            },
            TimeSpan.FromSeconds(10)
        );
    }

    private static void WaitForMoveButtonEnabled(IRenderedComponent<MudDialogProvider> provider)
    {
        provider.WaitForAssertion(
            () =>
            {
                IRenderedComponent<MudButton> moveButton = provider
                    .FindComponents<MudButton>()
                    .First(button => button.Markup.Contains("Button_Move"));
                Assert.DoesNotContain("disabled", moveButton.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);
        await _testDb.DisposeAsync().ConfigureAwait(false);
    }

    private async Task SeedLibraryAsync()
    {
        var library = new Library
        {
            Name = "Target Library",
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private static Manga CreateManga(int id, string title) =>
        new() { Id = id, PrimaryTitle = title };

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
