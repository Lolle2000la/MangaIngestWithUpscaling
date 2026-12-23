using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using MangaIngestWithUpscaling.Components.MangaManagement.Chapters;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Services.Analysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class ManualSplitDialogConcurrencyTests : BunitContext
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly TestDatabase _database;
    private readonly TestDbContextFactory _factory;
    private readonly ApplicationDbContext _observerContext;
    private readonly string _libraryRoot;
    private readonly int _chapterId;
    private readonly ITaskQueue _taskQueue = Substitute.For<ITaskQueue>();
    private readonly ISplitProcessingStateManager _stateManager =
        Substitute.For<ISplitProcessingStateManager>();
    private readonly ISplitProcessingCoordinator _coordinator =
        Substitute.For<ISplitProcessingCoordinator>();
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();
    private readonly IManualSplitService _manualSplitService = new MockManualSplitService();

    public ManualSplitDialogConcurrencyTests()
    {
        _database = TestDatabaseFactory.Create();
        _libraryRoot = Path.Combine(Path.GetTempPath(), $"manual-split-ui-{Guid.NewGuid():N}");
        string chapterDirectory = Path.Combine(_libraryRoot, "Series", "Chapter 1");
        Directory.CreateDirectory(chapterDirectory);
        File.WriteAllBytes(Path.Combine(chapterDirectory, "001.png"), [1, 2, 3]);

        using (ApplicationDbContext seed = _database.CreateContext())
        {
            Library library = new()
            {
                Name = "Manual Split Library",
                NotUpscaledLibraryPath = _libraryRoot,
                UpscaledLibraryPath = Path.Combine(_libraryRoot, "upscaled"),
            };
            Manga manga = new()
            {
                PrimaryTitle = "Test Series",
                Library = library,
                LibraryId = library.Id,
            };
            Chapter chapter = new()
            {
                FileName = "Chapter 1.cbz",
                RelativePath = "Series/Chapter 1",
                Manga = manga,
                MangaId = manga.Id,
            };
            manga.Chapters.Add(chapter);
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            seed.SaveChanges();
            _chapterId = chapter.Id;
        }

        _observerContext = _database.CreateContext();
        _factory = new TestDbContextFactory(_database);
        _coordinator
            .HasExistingApplyTaskAsync(
                Arg.Any<int>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(false);
        _stateManager
            .SetProcessingAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
        RegisterServices();
    }

    private void RegisterServices()
    {
        Services.AddMudServices();
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        // Stand-in for the circuit-scoped context: the dialog must not resolve or track entities on
        // it, it must use the factory instead.
        Services.AddSingleton(_observerContext);
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(_factory);
        Services.AddSingleton(_taskQueue);
        Services.AddSingleton(_stateManager);
        Services.AddSingleton(_coordinator);
        Services.AddSingleton(_snackbar);
        Services.AddSingleton(_manualSplitService);
        Services.AddSingleton(Substitute.For<IFileSystem>());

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

    private sealed record DialogHarness(
        IRenderedComponent<MudDialogProvider> Provider,
        IRenderedComponent<ManualSplitDialog> Dialog,
        IDialogReference Reference
    );

    private async Task<DialogHarness> OpenLoadedDialogAsync(DialogOptions? options = null)
    {
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference reference = await dialogs.ShowAsync<ManualSplitDialog>(
            null,
            new DialogParameters { { "ChapterId", _chapterId } },
            options ?? new DialogOptions()
        );
        provider.WaitForAssertion(
            () => Assert.NotEmpty(provider.FindComponents<ManualSplitDialog>()),
            TimeSpan.FromSeconds(10)
        );
        IRenderedComponent<ManualSplitDialog> dialog = provider.FindComponent<ManualSplitDialog>();
        dialog.WaitForAssertion(
            () =>
            {
                bool isLoading = GetField<bool>(dialog.Instance, "_isLoading");
                List<string> images = GetField<List<string>>(dialog.Instance, "_images");
                Assert.True(
                    !isLoading && images.Count == 1,
                    $"Expected the chapter image list to load: loading={isLoading}, images={images.Count}"
                );
            },
            TimeSpan.FromSeconds(10)
        );
        return new DialogHarness(provider, dialog, reference);
    }

    private static T GetField<T>(object instance, string name) =>
        (T)(
            instance.GetType().GetField(name, PrivateInstance)?.GetValue(instance)
            ?? throw new InvalidOperationException($"Missing field {name}")
        );

    private static void SetImageDimensionsAndSplits(ManualSplitDialog dialog, string imagePath)
    {
        GetField<Dictionary<string, (int Width, int Height)>>(dialog, "_imageDimensions")[
            imagePath
        ] = (800, 1000);
        GetField<Dictionary<string, List<int>>>(dialog, "_manualSplits")[imagePath] = [500];
    }

    private static string GetLoadedImagePath(ManualSplitDialog dialog)
    {
        List<string> images = GetField<List<string>>(dialog, "_images");
        Assert.Single(images);
        return images[0];
    }

    private static Task InvokeSave(ManualSplitDialog dialog)
    {
        MethodInfo method = typeof(ManualSplitDialog).GetMethod("Save", PrivateInstance)
            ?? throw new InvalidOperationException("Missing Save method");
        return (Task)(method.Invoke(dialog, null) ?? throw new InvalidOperationException());
    }

    private static void InvokeCancel(ManualSplitDialog dialog)
    {
        MethodInfo method = typeof(ManualSplitDialog).GetMethod("Cancel", PrivateInstance)
            ?? throw new InvalidOperationException("Missing Cancel method");
        method.Invoke(dialog, null);
    }

    private static IElement FindSaveButton(IRenderedComponent<ManualSplitDialog> component) =>
        component.FindAll("button").Last(button => button.TextContent.Trim() == "Button_Save");

    private static IElement FindCancelButton(IRenderedComponent<ManualSplitDialog> component) =>
        component.FindAll("button").Last(button => button.TextContent.Trim() == "Cancel");

    private static bool IsDisabled(IElement button) =>
        button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled");

    [Fact]
    public async Task ManualSplitDialog_SaveDoubleClick_AppliesFindingsAndEnqueuesOnce()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        var enqueueStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var enqueueRelease = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _taskQueue
            .EnqueueAsync(Arg.Any<ApplySplitsTask>())
            .Returns(_ =>
            {
                enqueueStarted.TrySetResult(true);
                return enqueueRelease.Task;
            });

        DialogHarness harness = await OpenLoadedDialogAsync();
        IRenderedComponent<ManualSplitDialog> component = harness.Dialog;
        Task? firstSave = null;
        Task? secondSave = null;
        try
        {
            SetImageDimensionsAndSplits(component.Instance, GetLoadedImagePath(component.Instance));
            component.Render();
            Assert.False(IsDisabled(FindSaveButton(component)));

            firstSave = component.InvokeAsync(() => InvokeSave(component.Instance));
            await enqueueStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            component.Render();
            Assert.True(IsDisabled(FindSaveButton(component)));
            Assert.True(IsDisabled(FindCancelButton(component)));

            // Cancel must be ignored while the save is running.
            await component.InvokeAsync(() => InvokeCancel(component.Instance));
            Assert.False(harness.Reference.Result.IsCompleted);

            secondSave = component.InvokeAsync(() => InvokeSave(component.Instance));
            await secondSave.WaitAsync(TimeSpan.FromSeconds(10), ct);

            enqueueRelease.TrySetResult(true);
            await firstSave.WaitAsync(TimeSpan.FromSeconds(10), ct);

            await _taskQueue.Received(1).EnqueueAsync(Arg.Any<ApplySplitsTask>());
            await _stateManager
                .Received(1)
                .SetProcessingAsync(
                    _chapterId,
                    _manualSplitService.ManualSplitVersion,
                    Arg.Any<ApplicationDbContext?>(),
                    Arg.Any<CancellationToken>()
                );
            DialogResult? closeResult = await harness.Reference.Result.WaitAsync(
                TimeSpan.FromSeconds(10),
                ct
            );
            Assert.NotNull(closeResult);
            Assert.False(closeResult.Canceled);

            await using ApplicationDbContext verify = _database.CreateContext();
            List<StripSplitFinding> findings = await verify
                .StripSplitFindings.Where(f => f.ChapterId == _chapterId)
                .ToListAsync(ct);
            StripSplitFinding finding = Assert.Single(findings);
            Assert.Equal("001", finding.PageFileName);
            Assert.Equal(_manualSplitService.ManualSplitVersion, finding.DetectorVersion);

            Assert.Empty(_observerContext.ChangeTracker.Entries());
            Assert.True(
                _factory.CreatedCount >= 2,
                "The dialog must load and save through short-lived factory contexts."
            );
        }
        finally
        {
            enqueueRelease.TrySetResult(true);
            if (secondSave is not null)
            {
                try
                {
                    await secondSave.WaitAsync(TimeSpan.FromSeconds(10), ct);
                }
                catch (Exception) { }
            }
            if (firstSave is not null)
            {
                try
                {
                    await firstSave.WaitAsync(TimeSpan.FromSeconds(10), ct);
                }
                catch (Exception) { }
            }
        }
    }

    [Fact]
    public async Task ManualSplitDialog_WhenSaveFails_LeavesDialogOpenAndAllowsRetry()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        int enqueueCalls = 0;
        _taskQueue
            .EnqueueAsync(Arg.Any<ApplySplitsTask>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref enqueueCalls) == 1)
                {
                    return Task.FromException(new InvalidOperationException("queue down"));
                }

                return Task.CompletedTask;
            });

        DialogHarness harness = await OpenLoadedDialogAsync();
        IRenderedComponent<ManualSplitDialog> component = harness.Dialog;
        SetImageDimensionsAndSplits(component.Instance, GetLoadedImagePath(component.Instance));
        component.Render();

        Task firstSave = component.InvokeAsync(() => InvokeSave(component.Instance));
        await firstSave.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.False(harness.Reference.Result.IsCompleted);
        Assert.NotEmpty(harness.Provider.FindComponents<ManualSplitDialog>());
        _snackbar
            .Received(1)
            .Add(
                Arg.Is<string>(message =>
                    message.Contains("Error_ApplySplitsFailure", StringComparison.Ordinal)
                    || message.Contains("queue down", StringComparison.Ordinal)
                ),
                Severity.Error,
                Arg.Any<Action<SnackbarOptions>?>()
            );

        // The guard must have been released when the first save failed.
        Task retry = component.InvokeAsync(() => InvokeSave(component.Instance));
        await retry.WaitAsync(TimeSpan.FromSeconds(10), ct);

        DialogResult? closeResult = await harness.Reference.Result.WaitAsync(
            TimeSpan.FromSeconds(10),
            ct
        );
        Assert.NotNull(closeResult);
        Assert.False(closeResult.Canceled);
        await _stateManager
            .Received(1)
            .SetProcessingAsync(
                _chapterId,
                _manualSplitService.ManualSplitVersion,
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            );

        await using ApplicationDbContext verify = _database.CreateContext();
        Assert.Single(
            await verify.StripSplitFindings.Where(f => f.ChapterId == _chapterId).ToListAsync(ct)
        );
        Assert.Empty(_observerContext.ChangeTracker.Entries());
    }

    [Fact]
    public async Task ManualSplitDialog_DefaultsPreventDismissalAndHideHeaderCloseButton()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        DialogHarness harness = await OpenLoadedDialogAsync(
            new DialogOptions { MaxWidth = MaxWidth.ExtraLarge, FullWidth = true }
        );
        try
        {
            // A caller that only sets layout options must still get a non-dismissible dialog from
            // the component's own default options.
            IMudDialogInstance dialogInstance = harness
                .Provider.FindComponent<MudDialogContainer>()
                .Instance;
            DialogOptions effective = dialogInstance.Options;
            Assert.False(effective.BackdropClick ?? true);
            Assert.False(effective.CloseOnEscapeKey ?? true);
            Assert.False(effective.CloseOnNavigation ?? true);
            Assert.False(effective.CloseButton ?? true);
            Assert.Empty(harness.Provider.FindAll(".mud-button-close"));

            // Cancel remains available while idle.
            await harness.Provider.InvokeAsync(() => FindCancelButton(harness.Dialog).Click());
            DialogResult? result = await harness.Reference.Result.WaitAsync(
                TimeSpan.FromSeconds(10),
                ct
            );
            Assert.NotNull(result);
            Assert.True(result.Canceled);
        }
        finally
        {
            if (!harness.Reference.Result.IsCompleted)
            {
                await harness.Provider.InvokeAsync(() => FindCancelButton(harness.Dialog).Click());
                await harness.Reference.Result.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    [Fact]
    public async Task ManualSplitDialog_WhenApplyTaskAlreadyQueued_RejectsSaveWithoutMutatingState()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        _coordinator
            .HasExistingApplyTaskAsync(
                Arg.Any<int>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        _taskQueue.EnqueueAsync(Arg.Any<ApplySplitsTask>()).Returns(Task.CompletedTask);

        DialogHarness harness = await OpenLoadedDialogAsync();
        IRenderedComponent<ManualSplitDialog> component = harness.Dialog;
        try
        {
            SetImageDimensionsAndSplits(component.Instance, GetLoadedImagePath(component.Instance));
            component.Render();

            Task save = component.InvokeAsync(() => InvokeSave(component.Instance));
            await save.WaitAsync(TimeSpan.FromSeconds(10), ct);

            _snackbar
                .Received(1)
                .Add(
                    Arg.Is<string>(message =>
                        message.Contains(
                            "Info_SplitApplicationAlreadyQueued",
                            StringComparison.Ordinal
                        )
                    ),
                    Severity.Info,
                    Arg.Any<Action<SnackbarOptions>?>()
                );
            await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<ApplySplitsTask>());
            await _stateManager
                .DidNotReceive()
                .SetProcessingAsync(
                    Arg.Any<int>(),
                    Arg.Any<int>(),
                    Arg.Any<ApplicationDbContext?>(),
                    Arg.Any<CancellationToken>()
                );
            Assert.False(harness.Reference.Result.IsCompleted);
            Assert.NotEmpty(harness.Provider.FindComponents<ManualSplitDialog>());

            await using (ApplicationDbContext verify = _database.CreateContext())
            {
                Assert.Empty(
                    await verify
                        .StripSplitFindings.Where(f => f.ChapterId == _chapterId)
                        .ToListAsync(ct)
                );
            }

            // The guard must be released again: Save is enabled and a retry after the existing task
            // clears succeeds.
            component.Render();
            Assert.False(IsDisabled(FindSaveButton(component)));
            _coordinator
                .HasExistingApplyTaskAsync(
                    Arg.Any<int>(),
                    Arg.Any<ApplicationDbContext?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(false);

            Task retry = component.InvokeAsync(() => InvokeSave(component.Instance));
            await retry.WaitAsync(TimeSpan.FromSeconds(10), ct);

            DialogResult? closeResult = await harness.Reference.Result.WaitAsync(
                TimeSpan.FromSeconds(10),
                ct
            );
            Assert.NotNull(closeResult);
            Assert.False(closeResult.Canceled);
            await _taskQueue.Received(1).EnqueueAsync(Arg.Any<ApplySplitsTask>());
            await using ApplicationDbContext verifyAfter = _database.CreateContext();
            Assert.Single(
                await verifyAfter
                    .StripSplitFindings.Where(f => f.ChapterId == _chapterId)
                    .ToListAsync(ct)
            );
        }
        finally
        {
            if (!harness.Reference.Result.IsCompleted)
            {
                await harness.Provider.InvokeAsync(() => FindCancelButton(harness.Dialog).Click());
                await harness.Reference.Result.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);
        await _database.DisposeAsync().ConfigureAwait(false);
        await _observerContext.DisposeAsync().ConfigureAwait(false);
        try
        {
            if (Directory.Exists(_libraryRoot))
            {
                Directory.Delete(_libraryRoot, recursive: true);
            }
        }
        catch (IOException) { }
    }
}
