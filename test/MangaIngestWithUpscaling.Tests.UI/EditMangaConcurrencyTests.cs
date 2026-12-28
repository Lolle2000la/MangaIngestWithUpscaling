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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class EditMangaConcurrencyTests : BunitContext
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
    private readonly RecordingLogger<EditManga> _logger = new();

    public EditMangaConcurrencyTests()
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
        Services.AddSingleton<ILogger<EditManga>>(_logger);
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
        Services.AddSingleton(TaskQueueUiTestSupport.CreateInertTaskRegistry());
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

    [Fact]
    public async Task EditManga_CancelAfterDraftEdits_LeavesTrackedGraphCleanAndNothingPersisted()
    {
        await SeedMangaAsync("Old Title", "Existing Alt");

        IRenderedComponent<EditManga> component = RenderEditManga();
        await SetPrimaryTitleAsync(component, "Draft Title");
        await OpenAlternativeTitlesTabAsync(component);
        await AddAlternativeTitleAsync(component, "New Alt");

        component.WaitForAssertion(
            () => Assert.Contains("New Alt", component.Markup),
            TimeSpan.FromSeconds(10)
        );
        // The draft edits live on the component, not on the tracked entity: editing the title
        // and adding an alt title to the draft must not queue any tracked mutation.
        Assert.False(_dbContext.ChangeTracker.HasChanges());
        Assert.DoesNotContain(_dbContext.ChangeTracker.Entries<MangaAlternativeTitle>(), entry =>
            entry.State == EntityState.Added
        );
        var trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
        Assert.Equal("Old Title", trackedManga.PrimaryTitle);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(trackedManga).State);

        // Flush the model's own change (an unrelated save) and verify the draft never lands.
        // First, discard via Cancel.
        await component.InvokeAsync(() =>
            component
                .FindAll("button")
                .First(button =>
                    button.TextContent.Trim() == "Cancel"
                    && !button.ClassList.Contains("rename-cancel-button")
                )
                .ClickAsync(new MouseEventArgs())
        );

        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        component.WaitForAssertion(
            () => Assert.EndsWith("/mangas", navigation.Uri),
            TimeSpan.FromSeconds(10)
        );

        Assert.Empty(
            _dbContext
                .ChangeTracker.Entries()
                .Where(entry =>
                    entry.State != EntityState.Unchanged && entry.State != EntityState.Detached
                )
                .Select(entry => $"{entry.Entity.GetType().Name}:{entry.State}")
        );
        Assert.False(_dbContext.ChangeTracker.HasChanges());

        Library trackedLibrary = await _dbContext.Libraries.SingleAsync(
            l => l.Id == 1,
            CancellationToken.None
        );
        trackedLibrary.Name = "Renamed Library";
        await _dbContext.SaveChangesAsync(CancellationToken.None);

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.Equal(["Existing Alt"], persisted.OtherTitles.Select(t => t.Title).ToArray());
    }

    [Fact]
    public async Task EditManga_SaveDoubleClick_EnqueuesRenameOnceAndDisablesSaveWhileBusy()
    {
        await SeedMangaAsync("Old Title");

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
        await SetPrimaryTitleAsync(component, "New Title");

        IRenderedComponent<MudButton> saveButton = component
            .FindComponents<MudButton>()
            .First(button => button.Markup.Contains("Save Changes"));
        await component.InvokeAsync(() =>
        {
            _ = saveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
            _ = saveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });

        try
        {
            await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            component.WaitForAssertion(
                () =>
                {
                    IElement save = component
                        .FindAll("button")
                        .First(button => button.TextContent.Contains("Save Changes"));
                    Assert.True(
                        save.HasAttribute("disabled") || save.ClassList.Contains("mud-disabled"),
                        "Save must be disabled while the rename is in flight."
                    );
                    // The busy flag is set before the first await, so the second click of the
                    // double click must not start a second save/preflight.
                    _metadataChanger
                        .Received(1)
                        .ResolveTitleCollisionAsync(1, "New Title", Arg.Any<CancellationToken>());
                },
                TimeSpan.FromSeconds(10)
            );

            promptRelease.TrySetResult(null);
            component.WaitForAssertion(
                () =>
                    _snackbar
                        .Received(1)
                        .Add("Rename to \"New Title\" added to the task queue.", Severity.Info),
                TimeSpan.FromSeconds(10)
            );
            _ = _taskQueue.Received(1).EnqueueAsync(Arg.Any<RenameMangaTask>());
        }
        finally
        {
            promptRelease.TrySetResult(null);
        }
    }

    [Fact]
    public async Task EditManga_Save_AppliesAlternativeTitleDraftDiffAndDeletesRemovedTitle()
    {
        await SeedMangaAsync("Old Title", "Keep Me", "Remove Me");

        IRenderedComponent<EditManga> component = RenderEditManga();
        await OpenAlternativeTitlesTabAsync(component);
        await AddAlternativeTitleAsync(component, "Added Title");
        await RemoveAlternativeTitleAsync(component, "Remove Me");

        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("Added Title", component.Markup);
                Assert.DoesNotContain("Remove Me", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );

        await InvokeSaveAndAwaitAsync(component);

        component.WaitForAssertion(
            () => _snackbar.Received(1).Add("Manga updated successfully.", Severity.Success),
            TimeSpan.FromSeconds(10)
        );
        Assert.False(_dbContext.ChangeTracker.HasChanges());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal(
            ["Added Title", "Keep Me"],
            persisted.OtherTitles.Select(t => t.Title).OrderBy(t => t).ToArray()
        );
    }

    [Fact]
    public async Task EditManga_Save_WhenTitlePreflightThrows_KeepsSavedNonTitleDraftsAndRestoresTitleDraft()
    {
        await SeedMangaAsync("Old Title");

        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromException<RenameResult?>(new InvalidOperationException("rename boom"))
            );

        IRenderedComponent<EditManga> component = RenderEditManga();
        await SetPrimaryTitleAsync(component, "New Title");
        await OpenAlternativeTitlesTabAsync(component);
        await AddAlternativeTitleAsync(component, "New Alt");

        await InvokeSaveAndAwaitAsync(component);

        component.WaitForAssertion(
            () => _snackbar.Received(1).Add("Error: rename boom", Severity.Error),
            TimeSpan.FromSeconds(10)
        );
        Assert.Contains(_logger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message == "Error saving manga 1"
        );

        // The non-title drafts were saved before the preflight ran and stay persisted; the
        // failure reloads the persisted state (title draft resets to the old title) and the
        // page stays on the details view without queuing anything.
        Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
        Assert.Equal("Old Title", trackedManga.PrimaryTitle);
        Assert.Contains(trackedManga.OtherTitles, title => title.Title == "New Alt");
        Assert.False(_dbContext.ChangeTracker.HasChanges());

        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());

        NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
        Assert.DoesNotContain("/mangas", navigation.Uri);

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.Equal(["New Alt"], persisted.OtherTitles.Select(t => t.Title).ToArray());
    }

    [Fact]
    public async Task EditManga_Save_WhenPromptCancels_KeepsSavedNonTitleDraftsAndWarns()
    {
        await SeedMangaAsync("Old Title", "Remove Me");

        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => Task.FromResult<RenameResult?>(RenameResult.Cancelled));

        IRenderedComponent<EditManga> component = RenderEditManga();
        await SetPrimaryTitleAsync(component, "New Title");
        await OpenAlternativeTitlesTabAsync(component);
        await RemoveAlternativeTitleAsync(component, "Remove Me");
        component.WaitForAssertion(
            () => Assert.DoesNotContain("Remove Me", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        await InvokeSaveAndAwaitAsync(component);

        // The prompt cancelled the rename, but the non-title drafts were already saved before
        // it ran: the removed alternative title stays removed, the title stays unchanged and
        // nothing is queued.
        component.WaitForAssertion(
            () => _snackbar.Received(1).Add("Rename cancelled", Severity.Warning),
            TimeSpan.FromSeconds(10)
        );
        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());
        _ = _metadataChanger
            .DidNotReceive()
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            );

        Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
        Assert.Equal("Old Title", trackedManga.PrimaryTitle);
        Assert.DoesNotContain(trackedManga.OtherTitles, title => title.Title == "Remove Me");
        Assert.False(_dbContext.ChangeTracker.HasChanges());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.Empty(persisted.OtherTitles);
    }

    [Theory]
    [InlineData(RenameResult.Merged)]
    [InlineData(RenameResult.Cancelled)]
    public async Task EditManga_Save_TitleCollisionPromptRunsOutsideCircuitGateAndKeepsSavedNonTitleDrafts(
        RenameResult collisionResolution
    )
    {
        await SeedMangaAsync("Old Title");

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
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
        await SetPrimaryTitleAsync(component, "New Title");
        await OpenAlternativeTitlesTabAsync(component);
        await AddAlternativeTitleAsync(component, "New Alt");

        IRenderedComponent<MudButton> saveButton = component
            .FindComponents<MudButton>()
            .First(button => button.Markup.Contains("Save Changes"));
        try
        {
            await component.InvokeAsync(() =>
            {
                _ = saveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
            });
            await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // While the collision prompt is open, a gated operation on the circuit must proceed:
            // the component must not be holding the circuit-wide gate across the prompt.
            CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
            await gate.RunAsync(() => Task.CompletedTask, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            promptRelease.TrySetResult(collisionResolution);

            string expectedMessage = collisionResolution switch
            {
                RenameResult.Merged => "A manga with this title already exists; merge queued",
                _ => "Rename cancelled",
            };
            Severity expectedSeverity =
                collisionResolution == RenameResult.Merged ? Severity.Info : Severity.Warning;
            component.WaitForAssertion(
                () => _snackbar.Received(1).Add(expectedMessage, expectedSeverity),
                TimeSpan.FromSeconds(10)
            );

            // The prompt resolved the rename itself (queued the merge or cancelled), so no
            // rename task is enqueued by the page and the inline changer never runs.
            _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());
            _ = _metadataChanger
                .DidNotReceive()
                .ChangeMangaTitle(
                    Arg.Any<Manga>(),
                    Arg.Any<string>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<IProgress<MangaRenameProgress>>()
                );

            // The non-title drafts were saved before the prompt ran; the title stays
            // unchanged and the page stays on the details view. The save flow reloads the
            // persisted state after the prompt resolves (detach + re-query). The re-query
            // runs as a split query, so the reloaded row can enter the change tracker before
            // its OtherTitles fix-up lands: poll until the tracked graph fully matches the
            // persisted state, not merely until the row is tracked again.
            component.WaitForAssertion(
                () =>
                {
                    Manga? trackedManga = _dbContext.MangaSeries.Local.SingleOrDefault(m =>
                        m.Id == 1
                    );
                    Assert.NotNull(trackedManga);
                    Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                    Assert.Contains(trackedManga.OtherTitles, title => title.Title == "New Alt");
                },
                TimeSpan.FromSeconds(10)
            );
            Assert.False(_dbContext.ChangeTracker.HasChanges());

            NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
            Assert.DoesNotContain("/mangas", navigation.Uri);

            await using ApplicationDbContext verify = _testDb.CreateContext();
            Manga persisted = await verify
                .MangaSeries.AsNoTracking()
                .Include(m => m.OtherTitles)
                .SingleAsync(m => m.Id == 1, CancellationToken.None);
            Assert.Equal("Old Title", persisted.PrimaryTitle);
            Assert.Equal(["New Alt"], persisted.OtherTitles.Select(t => t.Title).ToArray());
        }
        finally
        {
            promptRelease.TrySetResult(collisionResolution);
        }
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

    private async Task SeedMangaAsync(string title, params string[] otherTitles)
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
        foreach (string otherTitle in otherTitles)
        {
            manga.OtherTitles.Add(new MangaAlternativeTitle { Title = otherTitle, Manga = manga });
        }
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _dbContext.ChangeTracker.Clear();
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

    private static async Task SetPrimaryTitleAsync(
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

    private static async Task OpenAlternativeTitlesTabAsync(IRenderedComponent<EditManga> component)
    {
        // The page renders only a loading label until the async manga load completes; on slower
        // providers (Npgsql) the first render has no tabs yet, so wait for them before querying.
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll(".mud-tab"), element =>
                    element.TextContent.Contains("Alternative Titles")
                ),
            TimeSpan.FromSeconds(10)
        );
        await component.InvokeAsync(() =>
            component
                .FindAll(".mud-tab")
                .First(element => element.TextContent.Contains("Alternative Titles"))
                .ClickAsync(new MouseEventArgs())
        );
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindComponents<MudTextField<string>>(), field =>
                    field.Markup.Contains("Alternative Title")
                ),
            TimeSpan.FromSeconds(10)
        );
    }

    private static async Task AddAlternativeTitleAsync(
        IRenderedComponent<EditManga> component,
        string title
    )
    {
        IRenderedComponent<MudTextField<string>> altField = component
            .FindComponents<MudTextField<string>>()
            .First(field => field.Markup.Contains("Alternative Title"));
        await component.InvokeAsync(() => altField.Instance.ValueChanged.InvokeAsync(title));
        IRenderedComponent<MudButton> addButton = component
            .FindComponents<MudButton>()
            .First(button => button.Markup.Contains("Add Title"));
        await component.InvokeAsync(() =>
            addButton.Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );
    }

    private static async Task RemoveAlternativeTitleAsync(
        IRenderedComponent<EditManga> component,
        string title
    )
    {
        await component.InvokeAsync(() =>
        {
            IElement row = component
                .FindAll(".mud-list-item")
                .First(element => element.TextContent.Contains(title));
            IElement removeButton = row.QuerySelector("button")
                ?? throw new InvalidOperationException(
                    $"No remove button found for title '{title}'."
                );
            return removeButton.ClickAsync(new MouseEventArgs());
        });
    }

    private static async Task InvokeSaveAndAwaitAsync(IRenderedComponent<EditManga> component)
    {
        IRenderedComponent<MudButton> saveButton = component
            .FindComponents<MudButton>()
            .First(button => button.Markup.Contains("Save Changes"));
        await component.InvokeAsync(() =>
            saveButton.Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );
    }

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
