using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.MangaManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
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
    public async Task MergeMangaDialog_Submit_DoubleClickRunsMergerOnceAndDisablesButtons()
    {
        Manga primary = CreateManga(1, "Primary");
        Manga other = CreateManga(2, "Other");
        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _merger
            .MergeAsync(
                Arg.Any<Manga>(),
                Arg.Any<IEnumerable<Manga>>(),
                Arg.Any<CancellationToken>()
            )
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
                .First(button => button.Markup.Contains("Button_Merge"));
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
                _merger
                    .Received(1)
                    .MergeAsync(
                        primary,
                        Arg.Is<IEnumerable<Manga>>(mangas => mangas.SequenceEqual(new[] { other })),
                        Arg.Any<CancellationToken>()
                    );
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
            _ = _merger
                .Received(1)
                .MergeAsync(
                    primary,
                    Arg.Is<IEnumerable<Manga>>(mangas => mangas.SequenceEqual(new[] { other })),
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            release.TrySetResult(true);
        }
    }

    [Fact]
    public async Task MergeMangaDialog_Submit_WhenMergerThrows_ReportsAndClosesNotOk()
    {
        Manga primary = CreateManga(1, "Primary");
        Manga other = CreateManga(2, "Other");
        _merger
            .MergeAsync(
                Arg.Any<Manga>(),
                Arg.Any<IEnumerable<Manga>>(),
                Arg.Any<CancellationToken>()
            )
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
            .First(button => button.Markup.Contains("Button_Merge"));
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
        _snackbar.Received(1).Add("Error_Merging", Severity.Error);
        Assert.Contains(_mergeLogger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message == "Failed to merge mangas into 1"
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
        provider.WaitForAssertion(() =>
            Assert.NotEmpty(provider.FindComponents<MudSelect<Library>>())
        );

        Library target = new() { Id = 99, Name = "Target Library" };
        await provider.InvokeAsync(() =>
            provider
                .FindComponents<MudSelect<Library>>()
                .First()
                .Instance.ValueChanged.InvokeAsync(target)
        );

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
        provider.WaitForAssertion(() =>
            Assert.NotEmpty(provider.FindComponents<MudSelect<Library>>())
        );

        Library target = new() { Id = 99, Name = "Target Library" };
        await provider.InvokeAsync(() =>
            provider
                .FindComponents<MudSelect<Library>>()
                .First()
                .Instance.ValueChanged.InvokeAsync(target)
        );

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
        provider.WaitForAssertion(() =>
            Assert.NotEmpty(provider.FindComponents<MudSelect<Library>>())
        );

        MudDialog mudDialog = provider.FindComponents<MudDialog>().Single().Instance;
        Assert.NotNull(mudDialog.Options);
        Assert.False(mudDialog.Options.BackdropClick ?? true);
        Assert.False(mudDialog.Options.CloseOnEscapeKey ?? true);
        Assert.False(mudDialog.Options.CloseOnNavigation ?? true);
        Assert.False(mudDialog.Options.CloseButton ?? true);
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
