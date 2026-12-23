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
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class MangasConcurrencyTests : BunitContext
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _dbContext;
    private readonly IMangaMetadataChanger _metadataChanger =
        Substitute.For<IMangaMetadataChanger>();
    private readonly ITaskQueue _taskQueue = Substitute.For<ITaskQueue>();
    private readonly IDialogService _dialogService = Substitute.For<IDialogService>();
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();
    private readonly RecordingLogger<Mangas> _logger = new();

    public MangasConcurrencyTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<ILogger<Mangas>>(_logger);
        Services.AddSingleton(_dbContext);
        Services.AddSingleton(_metadataChanger);
        Services.AddSingleton(_taskQueue);
        Services.AddSingleton(_dialogService);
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

    [Fact]
    public async Task Mangas_MergeSelected_PassesNonDismissibleDialogOptionsAndResetsBusyState()
    {
        List<Manga> mangas = await SeedMangasAsync("First", "Second");
        IRenderedComponent<Mangas> component = await RenderMangasWithSelectionAsync(mangas);

        await AssertDialogLaunchOptionsAsync<MergeMangaDialog>(
            component,
            "OnMergeSelected",
            Array.Empty<object?>(),
            mangas[0]
        );
    }

    [Fact]
    public async Task Mangas_MoveSelected_PassesNonDismissibleDialogOptionsAndResetsBusyState()
    {
        List<Manga> mangas = await SeedMangasAsync("First", "Second");
        IRenderedComponent<Mangas> component = await RenderMangasWithSelectionAsync(mangas);

        await AssertDialogLaunchOptionsAsync<MoveMangasToLibraryDialog>(
            component,
            "OnMoveSelectedToNewLibrary",
            Array.Empty<object?>(),
            mangas[0]
        );
    }

    [Fact]
    public async Task Mangas_DeleteSelected_PassesNonDismissibleDialogOptionsAndResetsBusyState()
    {
        List<Manga> mangas = await SeedMangasAsync("First", "Second");
        IRenderedComponent<Mangas> component = await RenderMangasWithSelectionAsync(mangas);

        await AssertDialogLaunchOptionsAsync<DeleteMangasDialog>(
            component,
            "OnDeleteSelected",
            Array.Empty<object?>(),
            mangas[0]
        );
    }

    [Fact]
    public async Task Mangas_DeleteSpecific_PassesNonDismissibleDialogOptionsAndResetsBusyState()
    {
        List<Manga> mangas = await SeedMangasAsync("First", "Second");
        IRenderedComponent<Mangas> component = await RenderMangasWithSelectionAsync(mangas);

        await AssertDialogLaunchOptionsAsync<DeleteMangasDialog>(
            component,
            "OnDeleteSpecific",
            new object?[] { mangas[0] },
            mangas[0]
        );
    }

    [Fact]
    public async Task Mangas_PruneDetachedSelection_WaitsForGateAndDropsOnlyDetachedRows()
    {
        List<Manga> mangas = await SeedMangasAsync("Tracked", "Detached");
        IRenderedComponent<Mangas> component = await RenderMangasWithSelectionAsync(mangas);
        Manga tracked = mangas[0];
        Manga detached = mangas[1];
        _dbContext.Entry(detached).State = EntityState.Detached;

        CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
        var selected = (HashSet<Manga>)GetPrivateField(component.Instance, "selectedMangas");
        Assert.Contains(tracked, selected);
        Assert.Contains(detached, selected);

        var gateHeld = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseGate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task holder = gate.RunAsync(
            async () =>
            {
                gateHeld.TrySetResult(true);
                await releaseGate.Task;
            },
            CancellationToken.None
        );
        await gateHeld.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        MethodInfo pruneMethod = typeof(Mangas).GetMethod(
            "PruneDetachedSelectionAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        Task prune = (Task)pruneMethod.Invoke(component.Instance, null)!;

        // The gate is still held, so prune must not have touched the selection yet.
        Assert.False(prune.IsCompleted);
        Assert.Contains(detached, selected);
        Assert.Contains(tracked, selected);

        releaseGate.TrySetResult(true);
        await holder.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await prune.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.DoesNotContain(detached, selected);
        Assert.Contains(tracked, selected);
    }

    [Fact]
    public async Task Mangas_UpscaleSpecific_WhenEnqueueThrows_ReportsErrorAndResetsBusyState()
    {
        await SeedUpscaleMangaAsync();
        _taskQueue
            .EnqueueAsync(Arg.Any<UpscaleTask>())
            .Returns(call => Task.FromException(new InvalidOperationException("enqueue boom")));

        IRenderedComponent<Mangas> component = RenderMangas();
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                ),
            TimeSpan.FromSeconds(10)
        );

        await ClickUpscaleButtonAsync(component);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: enqueue boom", Severity.Error);
                Assert.Contains(_logger.Entries, entry =>
                    entry.Level == LogLevel.Error && entry.Message == "Error_Upscaling"
                );
                Assert.False((bool)GetPrivateField(component.Instance, "_isProcessing"));
            },
            TimeSpan.FromSeconds(10)
        );

        // The guard was released, so another action can run and report its own failure.
        await ClickUpscaleButtonAsync(component);
        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(2).EnqueueAsync(Arg.Any<UpscaleTask>());
                Assert.False((bool)GetPrivateField(component.Instance, "_isProcessing"));
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.Equal(2, _logger.Entries.Count(entry => entry.Level == LogLevel.Error));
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

    private async Task<List<Manga>> SeedMangasAsync(params string[] titles)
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
        var mangas = new List<Manga>();
        int nextId = 1;
        foreach (string title in titles)
        {
            var manga = new Manga
            {
                Id = nextId++,
                PrimaryTitle = title,
                Library = library,
                LibraryId = library.Id,
            };
            mangas.Add(manga);
        }
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.AddRange(mangas);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return mangas;
    }

    private async Task SeedUpscaleMangaAsync()
    {
        var profile = new UpscalerProfile
        {
            Id = 1,
            Name = "Test Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var library = new Library
        {
            Id = 1,
            Name = "Test Library",
            UpscalerProfileId = profile.Id,
            UpscalerProfile = profile,
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        var manga = new Manga
        {
            Id = 1,
            PrimaryTitle = "Old Title",
            Library = library,
            LibraryId = library.Id,
        };
        var chapter = new Chapter
        {
            Id = 1,
            FileName = "chapter1.cbz",
            RelativePath = "Old Title/chapter1.cbz",
            Manga = manga,
            MangaId = manga.Id,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        _dbContext.UpscalerProfiles.Add(profile);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private IRenderedComponent<Mangas> RenderMangas()
    {
        RenderFragment popover = builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
        };
        Render(popover);
        return Render<Mangas>();
    }

    private async Task<IRenderedComponent<Mangas>> RenderMangasWithSelectionAsync(
        List<Manga> mangas
    )
    {
        IRenderedComponent<Mangas> component = RenderMangas();
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains(mangas[0].PrimaryTitle)
                ),
            TimeSpan.FromSeconds(10)
        );
        var selected = (HashSet<Manga>)GetPrivateField(component.Instance, "selectedMangas");
        selected.Clear();
        foreach (Manga manga in mangas)
        {
            selected.Add(manga);
        }
        await Task.CompletedTask;
        return component;
    }

    private async Task AssertDialogLaunchOptionsAsync<TDialog>(
        IRenderedComponent<Mangas> component,
        string handlerName,
        object?[] handlerArgs,
        Manga expectedRetained
    )
        where TDialog : IComponent
    {
        var shown = new TaskCompletionSource<DialogOptions>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var result = new TaskCompletionSource<DialogResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogReference = Substitute.For<IDialogReference>();
        dialogReference.Result.Returns(result.Task);
        _dialogService
            .ShowAsync<TDialog>(
                Arg.Any<string>(),
                Arg.Any<DialogParameters>(),
                Arg.Any<DialogOptions>()
            )
            .Returns(call =>
            {
                DialogOptions? options = call.ArgAt<DialogOptions?>(2);
                if (options is null)
                {
                    throw new InvalidOperationException(
                        "ShowAsync was called without DialogOptions."
                    );
                }
                shown.TrySetResult(options);
                return Task.FromResult(dialogReference);
            });

        MethodInfo handler = typeof(Mangas).GetMethod(
            handlerName,
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        Task handlerTask = component.InvokeAsync(() =>
            (Task)handler.Invoke(component.Instance, handlerArgs)!
        );

        DialogOptions captured = await shown.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.False(captured.BackdropClick ?? true);
        Assert.False(captured.CloseOnEscapeKey ?? true);
        Assert.False(captured.CloseOnNavigation ?? true);
        Assert.False(captured.CloseButton ?? true);
        Assert.True((bool)GetPrivateField(component.Instance, "_isProcessing"));

        result.TrySetResult(DialogResult.Ok(true));
        await handlerTask.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.False((bool)GetPrivateField(component.Instance, "_isProcessing"));
        var selected = (HashSet<Manga>)GetPrivateField(component.Instance, "selectedMangas");
        Assert.Contains(expectedRetained, selected);
    }

    private static async Task ClickUpscaleButtonAsync(IRenderedComponent<Mangas> component)
    {
        await component.InvokeAsync(() =>
            component
                .FindAll("button")
                .First(button => button.GetAttribute("title") == "Upscale")
                .Click(new MouseEventArgs())
        );
    }

    private static object GetPrivateField(object target, string name) =>
        target
            .GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(target)!;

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
