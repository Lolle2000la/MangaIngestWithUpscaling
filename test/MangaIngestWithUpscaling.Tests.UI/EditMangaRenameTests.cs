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
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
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

    [Fact]
    public async Task EditManga_RenameShowsBusyDisablesControlsAndReportsProgress()
    {
        await SeedMangaAsync();

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<RenameResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        IProgress<MangaRenameProgress>? capturedProgress = null;
        CancellationToken capturedToken = default;

        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(call =>
            {
                capturedProgress = call.ArgAt<IProgress<MangaRenameProgress>?>(4);
                capturedToken = call.ArgAt<CancellationToken>(3);
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<EditManga> component = RenderEditManga();
        await TriggerSaveAsync(component, "New Title");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);

        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("Renaming to \"New Title\"...", component.Markup);
                Assert.NotEmpty(component.FindComponents<MudProgressLinear>());
                Assert.NotNull(FindEnabledCancelButton(component));
                Assert.False(capturedToken.IsCancellationRequested);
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
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.NotNull(capturedProgress);

        capturedProgress!.Report(new MangaRenameProgress(null, null, RenamePhase.Preparing, null));
        component.WaitForAssertion(
            () => Assert.Contains("Preparing rename...", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        capturedProgress.Report(
            new MangaRenameProgress(null, null, RenamePhase.WaitingForGate, null)
        );
        component.WaitForAssertion(
            () => Assert.Contains("Waiting for the library to be free...", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        capturedProgress.Report(new MangaRenameProgress(2, 1, RenamePhase.Checking, "ch1.cbz"));
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("Checking chapters 1/2...", component.Markup);
                Assert.Contains("ch1.cbz", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );

        capturedProgress.Report(new MangaRenameProgress(2, 2, RenamePhase.Moving, "ch2.cbz"));
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("Moving chapters 2/2...", component.Markup);
                Assert.Contains("ch2.cbz", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );

        capturedProgress.Report(new MangaRenameProgress(2, 2, RenamePhase.Completed, null));
        component.WaitForAssertion(
            () => Assert.Contains("Finishing up...", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        release.TrySetResult(RenameResult.Ok);

        component.WaitForAssertion(
            () =>
            {
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                Assert.Null(FindEnabledCancelButton(component));
                Assert.DoesNotContain("Finishing up...", component.Markup);
                _snackbar.Received(1).Add("Manga updated successfully.", Severity.Success);
            },
            TimeSpan.FromSeconds(10)
        );

        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        Assert.EndsWith("/mangas", navigation.Uri);
    }

    [Fact]
    public async Task EditManga_RenameCancelButtonCancelsTokenAndShowsWarningNotError()
    {
        await SeedMangaAsync();

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        CancellationToken capturedToken = default;

        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(async call =>
            {
                capturedToken = call.ArgAt<CancellationToken>(3);
                started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, capturedToken);
                return RenameResult.Ok;
            });

        IRenderedComponent<EditManga> component = RenderEditManga();
        await TriggerSaveAsync(component, "New Title");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);

        component.WaitForAssertion(
            () => Assert.NotNull(FindEnabledCancelButton(component)),
            TimeSpan.FromSeconds(10)
        );

        IElement cancelButton = FindEnabledCancelButton(component)!;
        await component.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        component.WaitForAssertion(
            () =>
            {
                Assert.True(capturedToken.IsCancellationRequested);
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                Assert.Null(FindEnabledCancelButton(component));
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Success, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task EditManga_RenameCancelAfterTitleCommittedReloadsPersistedStateAndDoesNotRenameAgain()
    {
        await SeedMangaAsync();

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        CancellationToken capturedToken = default;
        int renameCalls = 0;

        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(async call =>
            {
                renameCalls++;
                string newTitle = call.ArgAt<string>(1);
                bool addOld = call.ArgAt<bool>(2);
                capturedToken = call.ArgAt<CancellationToken>(3);

                // The backend commits the title transaction before moving files and can then
                // observe cancellation while moving them. Commit through a dedicated context on
                // the thread pool so the fake backend writer never races the component-scoped
                // context or depends on the renderer synchronization context.
                await Task.Run(async () =>
                    {
                        await using ApplicationDbContext backendContext = _testDb.CreateContext();
                        Manga persistedManga = await backendContext
                            .MangaSeries.Include(m => m.OtherTitles)
                            .SingleAsync(m => m.Id == 1, CancellationToken.None)
                            .ConfigureAwait(false);
                        persistedManga.ChangePrimaryTitle(newTitle, addOld);
                        await backendContext
                            .SaveChangesAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                    })
                    .ConfigureAwait(false);

                started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, capturedToken).ConfigureAwait(false);
                return RenameResult.Ok;
            });

        IRenderedComponent<EditManga> component = RenderEditManga();
        await TriggerSaveAsync(component, "New Title");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and no
        // render happens between the fake reaching the commit and the test cancelling it.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);
        component.WaitForAssertion(
            () => Assert.NotNull(FindEnabledCancelButton(component)),
            TimeSpan.FromSeconds(10)
        );

        IElement cancelButton = FindEnabledCancelButton(component)!;
        await component.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        component.WaitForAssertion(
            () =>
            {
                Assert.True(capturedToken.IsCancellationRequested);
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                Assert.Null(FindEnabledCancelButton(component));
                Assert.Contains("New Title", component.Markup);
                Assert.Contains(
                    "New Title",
                    component.FindComponents<MudTextField<string>>().First().Markup
                );
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());

        await using ApplicationDbContext verifyContext = _testDb.CreateContext();
        Manga persisted = await verifyContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("New Title", persisted.PrimaryTitle);
        Assert.Contains(persisted.OtherTitles, title => title.Title == "Old Title");

        // Saving again without editing must not attempt a second rename: originalTitle and the
        // displayed manga must match the reloaded persisted state.
        await InvokeSaveAndAwaitAsync(component);
        _snackbar.Received(1).Add("Manga updated successfully.", Severity.Success);
        Assert.Equal(1, renameCalls);
        await _metadataChanger
            .Received(1)
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            );
    }

    [Fact]
    public async Task EditManga_RenameCancelWithCommittedChapterPathsDetachesTrackedChaptersAndReloadsPersistedState()
    {
        await SeedMangaAsync();
        await SeedChapterAsync();

        // Pin the component's own detach contract instead of EF's incidental behaviour: with the
        // default Immediate cascade timing, detaching the manga already removes the tracked
        // chapters from the change tracker, so the test would pass even if EditManga stopped
        // detaching them explicitly. Never makes the explicit chapter detach load-bearing.
        _dbContext.ChangeTracker.CascadeDeleteTiming = CascadeTiming.Never;

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        CancellationToken capturedToken = default;

        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(async call =>
            {
                string newTitle = call.ArgAt<string>(1);
                bool addOld = call.ArgAt<bool>(2);
                capturedToken = call.ArgAt<CancellationToken>(3);

                // The backend commits the title and the chapter paths before the file moves and
                // can then observe cancellation. Commit through a dedicated context on the thread
                // pool so the fake backend writer never races the component-scoped context.
                await Task.Run(async () =>
                {
                    await using ApplicationDbContext backendContext = _testDb.CreateContext();
                    Manga persistedManga = await backendContext
                        .MangaSeries.Include(m => m.OtherTitles)
                        .SingleAsync(m => m.Id == 1, CancellationToken.None)
                        .ConfigureAwait(false);
                    persistedManga.ChangePrimaryTitle(newTitle, addOld);

                    Chapter persistedChapter = await backendContext
                        .Chapters.SingleAsync(c => c.Id == 1, CancellationToken.None)
                        .ConfigureAwait(false);
                    persistedChapter.RelativePath = "New Title/Chapter 1.cbz";
                    await backendContext
                        .SaveChangesAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                });

                // The changer also mutates the entities it was handed, which are tracked by the
                // component-scoped context; without detaching them on cancellation those
                // modifications would stay pending and could be persisted over the committed row.
                // Resumed on the renderer synchronization context, so no render races the writes.
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Chapter trackedChapter = _dbContext.Chapters.Local.Single(c => c.Id == 1);
                trackedManga.PrimaryTitle = newTitle;
                trackedChapter.RelativePath = "New Title/Chapter 1.cbz";

                started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, capturedToken).ConfigureAwait(false);
                return RenameResult.Ok;
            });

        IRenderedComponent<EditManga> component = RenderEditManga();
        await TriggerSaveAsync(component, "New Title");

        // Wait on the TCS itself: no component render happens between the commit and the cancel.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);
        component.WaitForAssertion(
            () => Assert.NotNull(FindEnabledCancelButton(component)),
            TimeSpan.FromSeconds(10)
        );

        IElement cancelButton = FindEnabledCancelButton(component)!;
        await component.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        component.WaitForAssertion(
            () =>
            {
                Assert.True(capturedToken.IsCancellationRequested);
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                Assert.Null(FindEnabledCancelButton(component));
                // The cancelled rename must show the persisted title, not the pre-rename one.
                Assert.Contains("New Title", component.Markup);
                Assert.Contains(
                    "New Title",
                    component.FindComponents<MudTextField<string>>().First().Markup
                );
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());

        // The reloaded chapter carries the committed path, and no stale modification may remain
        // pending on the component context: a later save must not write the cancelled rename's
        // in-memory chapter state over the database.
        Chapter trackedChapterAfterReload = _dbContext.Chapters.Local.Single(c => c.Id == 1);
        Assert.Equal("New Title/Chapter 1.cbz", trackedChapterAfterReload.RelativePath);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task EditManga_EmbeddedChapterListActionsAreDisabledWhileTitleRenameRuns()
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

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<RenameResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(call =>
            {
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<EditManga> component = RenderEditManga();
        await TriggerSaveAsync(component, "New Title");
        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);

        IElement chaptersTab = component
            .FindAll(".mud-tab")
            .First(tab => tab.TextContent.Contains("Chapters"));
        await component.InvokeAsync(() => chaptersTab.ClickAsync(new MouseEventArgs()));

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
        Assert.All(rowButtons, button =>
            Assert.True(
                button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled"),
                "Embedded ChapterList row actions must be disabled while the parent rename runs"
            )
        );

        int inputsBefore = component.FindComponents<MudInput<string>>().Count;
        await component.InvokeAsync(() => chapterRow.ClickAsync(new MouseEventArgs()));
        Assert.Equal(inputsBefore, component.FindComponents<MudInput<string>>().Count);

        release.TrySetResult(RenameResult.Ok);
        component.WaitForAssertion(
            () => Assert.Empty(component.FindComponents<MudProgressLinear>()),
            TimeSpan.FromSeconds(10)
        );

        // The embedded ChapterList transitions from its disabled snapshot to its tracked state when
        // the rename releases Disabled; wait for that reload and the integrity check it starts so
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
