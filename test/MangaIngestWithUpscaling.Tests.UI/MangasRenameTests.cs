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
using MangaIngestWithUpscaling.Services.MetadataHandling;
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

public class MangasRenameTests : BunitContext
{
    private TestDatabaseHelper.TestDbContext _testDb = null!;
    private ApplicationDbContext _dbContext = null!;
    private IMangaMetadataChanger _metadataChanger = null!;
    private ITaskQueue _taskQueue = null!;
    private IDialogService _dialogService = null!;
    private ISnackbar _snackbar = null!;

    public MangasRenameTests()
    {
        _metadataChanger = Substitute.For<IMangaMetadataChanger>();
        _taskQueue = Substitute.For<ITaskQueue>();
        _dialogService = Substitute.For<IDialogService>();
        _snackbar = Substitute.For<ISnackbar>();

        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<ILogger<Mangas>>(Substitute.For<ILogger<Mangas>>());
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

    private async Task<Manga> SeedMangaAsync(string title = "Old Title", bool? shouldUpscale = null)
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
            ShouldUpscale = shouldUpscale,
            Library = library,
            LibraryId = library.Id,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return manga;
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

    private async Task<Manga> SeedSecondMangaAsync(string title = "Second Title")
    {
        Library library = await _dbContext.Libraries.SingleAsync(
            l => l.Id == 1,
            CancellationToken.None
        );
        var manga = new Manga
        {
            Id = 2,
            PrimaryTitle = title,
            Library = library,
            LibraryId = library.Id,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return manga;
    }

    private void StubPostCommitFailure(Exception exceptionToThrow)
    {
        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(call => CommitTitleThenThrowAsync(call.ArgAt<string>(1), exceptionToThrow));
    }

    private async Task<RenameResult> CommitTitleThenThrowAsync(
        string newTitle,
        Exception exceptionToThrow
    )
    {
        // Commit the title and the chapter path through a dedicated context, like the real
        // changer's serializable title transaction does before file moves.
        await Task.Run(async () =>
        {
            await using ApplicationDbContext backendContext = _testDb.CreateContext();
            Manga persistedManga = await backendContext
                .MangaSeries.Include(m => m.OtherTitles)
                .SingleAsync(m => m.Id == 1, CancellationToken.None)
                .ConfigureAwait(false);
            persistedManga.ChangePrimaryTitle(newTitle, true);
            Chapter persistedChapter = await backendContext
                .Chapters.SingleAsync(c => c.Id == 1, CancellationToken.None)
                .ConfigureAwait(false);
            persistedChapter.RelativePath = $"{newTitle}/Chapter 1.cbz";
            await backendContext.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        });
        throw exceptionToThrow;
    }

    private static IElement? FindCancelEditButton(IRenderedComponent<Mangas> component) =>
        component
            .FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Cancel edit") == true);

    private static async Task OpenRowEditorAsync(
        IRenderedComponent<Mangas> component,
        string rowTitle
    )
    {
        component.WaitForAssertion(
            () => Assert.Contains(component.FindAll("td"), td => td.TextContent.Contains(rowTitle)),
            TimeSpan.FromSeconds(10)
        );

        IElement row = component
            .FindAll("tr")
            .First(tr => tr.QuerySelectorAll("td").Any() && tr.TextContent.Contains(rowTitle));
        await component.InvokeAsync(() => row.ClickAsync(new MouseEventArgs()));

        component.WaitForAssertion(
            () =>
                Assert.True(
                    component.FindComponents<MudTextField<string>>().Count >= 2,
                    "Expected the row title editor to appear"
                ),
            TimeSpan.FromSeconds(10)
        );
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

    private static async Task BeginRenameAsync(
        IRenderedComponent<Mangas> component,
        string newTitle,
        bool? toggleShouldUpscaleTo = null
    )
    {
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                ),
            TimeSpan.FromSeconds(10)
        );

        IElement row = component
            .FindAll("tr")
            .First(tr => tr.QuerySelectorAll("td").Any() && tr.TextContent.Contains("Old Title"));
        await component.InvokeAsync(() => row.ClickAsync(new MouseEventArgs()));

        // The toolbar search box is always a MudTextField; the row enters edit mode once a second
        // one (the title editor) appears.
        component.WaitForAssertion(
            () =>
                Assert.True(
                    component.FindComponents<MudTextField<string>>().Count >= 2,
                    "Expected the row title editor to appear"
                ),
            TimeSpan.FromSeconds(10)
        );

        IRenderedComponent<MudTextField<string>> titleField = component
            .FindComponents<MudTextField<string>>()
            .Last();
        await component.InvokeAsync(() => titleField.Instance.ValueChanged.InvokeAsync(newTitle));

        if (toggleShouldUpscaleTo is bool shouldUpscale)
        {
            IRenderedComponent<MudCheckBox<bool?>> shouldUpscaleField = component
                .FindComponents<MudCheckBox<bool?>>()
                .Last();
            await component.InvokeAsync(() =>
                shouldUpscaleField.Instance.ValueChanged.InvokeAsync(shouldUpscale)
            );
        }

        IElement? commitButton = component
            .FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
        Assert.NotNull(commitButton);
        // Fire-and-forget click: the commit handler blocks until the fake changer returns.
        await component.InvokeAsync(() => commitButton!.Click(new MouseEventArgs()));
    }

    private static bool HasCancelButton(IRenderedComponent<Mangas> component) =>
        component.FindAll("button").Any(b => b.TextContent.Contains("Cancel"));

    [Fact]
    public async Task Mangas_RenameShowsProgressAndCancelBeforeFirstProgressCallback()
    {
        await SeedMangaAsync();

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<RenameResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        string? capturedTitle = null;
        CancellationToken capturedToken = default;
        IProgress<MangaRenameProgress>? capturedProgress = null;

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
                capturedTitle = call.ArgAt<string>(1);
                capturedToken = call.ArgAt<CancellationToken>(3);
                capturedProgress = call.ArgAt<IProgress<MangaRenameProgress>?>(4);
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);

        // The fake never reports progress, so anything rendered here had to be rendered before the
        // changer was awaited. Without the pre-call RefreshAsync the bar/status/cancel stay absent.
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("Renaming to \"New Title\"...", component.Markup);
                Assert.NotEmpty(component.FindComponents<MudProgressLinear>());
                Assert.True(HasCancelButton(component));
                Assert.False(capturedToken.IsCancellationRequested);
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.NotNull(capturedProgress);
        Assert.Equal("New Title", capturedTitle);

        release.TrySetResult(RenameResult.Ok);

        component.WaitForAssertion(
            () =>
            {
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                Assert.False(HasCancelButton(component));
                Assert.DoesNotContain("Renaming to \"New Title\"...", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task Mangas_RenameProgressPhasesUpdateStatusAndCompletedResetsBusy()
    {
        await SeedMangaAsync();

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<RenameResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        IProgress<MangaRenameProgress>? capturedProgress = null;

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
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);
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

        capturedProgress.Report(new MangaRenameProgress(3, 1, RenamePhase.Checking, "ch1.cbz"));
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("Checking chapters 1/3...", component.Markup);
                Assert.Contains("ch1.cbz", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );

        capturedProgress.Report(new MangaRenameProgress(3, 2, RenamePhase.Moving, "ch2.cbz"));
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("Moving chapters 2/3...", component.Markup);
                Assert.Contains("ch2.cbz", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );

        capturedProgress.Report(new MangaRenameProgress(3, 3, RenamePhase.Completed, null));
        component.WaitForAssertion(
            () => Assert.Contains("Finishing up...", component.Markup),
            TimeSpan.FromSeconds(10)
        );

        release.TrySetResult(RenameResult.Ok);

        component.WaitForAssertion(
            () =>
            {
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                Assert.False(HasCancelButton(component));
                Assert.DoesNotContain("Finishing up...", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task Mangas_RenameCancelButtonCancelsTokenAndShowsWarningNotError()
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

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);
        component.WaitForAssertion(
            () => Assert.True(HasCancelButton(component)),
            TimeSpan.FromSeconds(10)
        );

        IElement cancelButton = component
            .FindAll("button")
            .First(b => b.TextContent.Contains("Cancel"));
        await component.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        component.WaitForAssertion(
            () =>
            {
                Assert.True(capturedToken.IsCancellationRequested);
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                Assert.False(HasCancelButton(component));
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());

        component.WaitForAssertion(
            () =>
            {
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persistedManga.PrimaryTitle);
    }

    [Theory]
    [InlineData(
        RenameResult.Merged,
        "A manga with this title already exists; merge queued",
        Severity.Info
    )]
    [InlineData(RenameResult.Cancelled, "Rename cancelled", Severity.Warning)]
    public async Task Mangas_RowRename_TitleCollisionPromptRunsOutsideCircuitGateAndKeepsPersistedState(
        RenameResult collisionResolution,
        string expectedMessage,
        Severity expectedSeverity
    )
    {
        await SeedMangaAsync(shouldUpscale: false);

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

        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);
            await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // While the collision prompt is open, a gated operation on the circuit must proceed:
            // the component must not be holding the circuit-wide gate across the prompt.
            CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
            await gate.RunAsync(() => Task.CompletedTask, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            promptRelease.TrySetResult(collisionResolution);

            component.WaitForAssertion(
                () =>
                {
                    _snackbar.Received(1).Add(expectedMessage, expectedSeverity);
                    Assert.Contains(component.FindAll("td"), td =>
                        td.TextContent.Contains("Old Title")
                    );
                },
                TimeSpan.FromSeconds(10)
            );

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
            Assert.False(trackedManga.ShouldUpscale);
            Assert.False(_dbContext.ChangeTracker.HasChanges());

            await using ApplicationDbContext verify = _testDb.CreateContext();
            Manga persisted = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == 1, CancellationToken.None);
            Assert.Equal("Old Title", persisted.PrimaryTitle);
            Assert.False(persisted.ShouldUpscale);
        }
        finally
        {
            promptRelease.TrySetResult(collisionResolution);
        }
    }

    [Fact]
    public async Task Mangas_RowRename_PreflightConfirmedButChangerCancels_RestoresRowEditAndLeavesContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns((RenameResult?)null);
        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(RenameResult.Cancelled);

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _metadataChanger
                    .Received(1)
                    .ResolveTitleCollisionAsync(1, "New Title", Arg.Any<CancellationToken>());
                _metadataChanger
                    .Received(1)
                    .ChangeMangaTitle(
                        Arg.Any<Manga>(),
                        "New Title",
                        Arg.Any<bool>(),
                        Arg.Any<CancellationToken>(),
                        Arg.Any<IProgress<MangaRenameProgress>>()
                    );
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        component.WaitForAssertion(
            () =>
            {
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                Assert.False(trackedManga.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify.MangaSeries.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.False(persisted.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_PreflightThrows_ReportsErrorRestoresRowAndLeavesContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromException<RenameResult?>(new InvalidOperationException("preflight boom"))
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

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
        Assert.False(trackedManga.ShouldUpscale);
        Assert.False(_dbContext.ChangeTracker.HasChanges());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify.MangaSeries.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.False(persisted.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_PostCommitCancellationShowsPersistedTitleAndChaptersAndLeavesContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();
        StubPostCommitFailure(new OperationCanceledException("post-commit cancellation"));

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("New Title", trackedManga.PrimaryTitle);
                Assert.False(trackedManga.ShouldUpscale);
                Chapter trackedChapter = _dbContext.Chapters.Local.Single(c => c.Id == 1);
                Assert.Equal("New Title/Chapter 1.cbz", trackedChapter.RelativePath);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("New Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.Include(m => m.OtherTitles)
            .AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("New Title", persistedManga.PrimaryTitle);
        Assert.False(persistedManga.ShouldUpscale);
        Assert.Contains(persistedManga.OtherTitles, title => title.Title == "Old Title");
        Chapter persistedChapter = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == 1, CancellationToken.None);
        Assert.Equal("New Title/Chapter 1.cbz", persistedChapter.RelativePath);
    }

    [Fact]
    public async Task Mangas_RowRename_PostCommitExceptionShowsPersistedTitleAndLeavesContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();
        StubPostCommitFailure(new InvalidOperationException("post-commit boom"));

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: post-commit boom", Severity.Error);
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("New Title", trackedManga.PrimaryTitle);
                Assert.False(trackedManga.ShouldUpscale);
                Chapter trackedChapter = _dbContext.Chapters.Local.Single(c => c.Id == 1);
                Assert.Equal("New Title/Chapter 1.cbz", trackedChapter.RelativePath);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("New Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Warning, Arg.Any<Action<SnackbarOptions>?>());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("New Title", persistedManga.PrimaryTitle);
        Assert.False(persistedManga.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_PreCommitCancellationRestoresPersistedTitleAndLeavesContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();
        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(call =>
                Task.FromException<RenameResult>(
                    new OperationCanceledException("pre-commit cancellation")
                )
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                Assert.False(trackedManga.ShouldUpscale);
                Chapter trackedChapter = _dbContext.Chapters.Local.Single(c => c.Id == 1);
                Assert.Equal("Old Title/Chapter 1.cbz", trackedChapter.RelativePath);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persistedManga.PrimaryTitle);
        Assert.False(persistedManga.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_InnerChangerExceptionRestoresRowAndLeavesContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);
        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(call =>
                Task.FromException<RenameResult>(new InvalidOperationException("changer boom"))
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: changer boom", Severity.Error);
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                Assert.False(trackedManga.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persistedManga.PrimaryTitle);
        Assert.False(persistedManga.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowEditCancel_SerializesTrackerRestoreThroughCircuitGate()
    {
        await SeedMangaAsync(shouldUpscale: false);

        IRenderedComponent<Mangas> component = RenderMangas();
        await OpenRowEditorAsync(component, "Old Title");
        IRenderedComponent<MudTextField<string>> titleField = component
            .FindComponents<MudTextField<string>>()
            .Last();
        await component.InvokeAsync(() =>
            titleField.Instance.ValueChanged.InvokeAsync("New Title")
        );

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
        var gateHeld = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseGate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task holder = Task.Run(
            async () =>
            {
                await gate.RunAsync(async () =>
                {
                    gateHeld.TrySetResult(true);
                    await releaseGate.Task;
                });
            },
            ct
        );

        try
        {
            await gateHeld.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            IElement? cancelButton = FindCancelEditButton(component);
            Assert.NotNull(cancelButton);
            await component.InvokeAsync(() => cancelButton!.Click(new MouseEventArgs()));

            // The synchronous cancel callback must not mutate the shared tracker while the gate
            // is held by another operation; its restore is queued behind the gate.
            Manga trackedWhileHeld = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
            Assert.Equal("New Title", trackedWhileHeld.PrimaryTitle);
        }
        finally
        {
            releaseGate.TrySetResult(true);
        }

        await holder.WaitAsync(TimeSpan.FromSeconds(10), ct);
        component.WaitForAssertion(
            () =>
            {
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                Assert.False(trackedManga.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task Mangas_RowRename_SecondRowEditDuringTitlePreflightDoesNotClobberFirstCommit()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedSecondMangaAsync();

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
                Manga manga = call.ArgAt<Manga>(0);
                string newTitle = call.ArgAt<string>(1);
                manga.PrimaryTitle = newTitle;
                return Task.FromResult(RenameResult.Ok);
            });

        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title");
            await promptStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );

            // While the first row's title-collision preflight is awaiting the user, start and
            // cancel an edit on a second row. The first commit must keep its own pre-edit
            // snapshot and finish.
            await OpenRowEditorAsync(component, "Second Title");
            IRenderedComponent<MudTextField<string>> secondTitleField = component
                .FindComponents<MudTextField<string>>()
                .Last();
            await component.InvokeAsync(() =>
                secondTitleField.Instance.ValueChanged.InvokeAsync("Second Edited")
            );
            IElement? cancelButton = FindCancelEditButton(component);
            Assert.NotNull(cancelButton);
            await component.InvokeAsync(() => cancelButton!.Click(new MouseEventArgs()));

            component.WaitForAssertion(
                () =>
                {
                    Manga second = _dbContext.MangaSeries.Local.Single(m => m.Id == 2);
                    Assert.Equal("Second Title", second.PrimaryTitle);
                    Assert.Equal(EntityState.Unchanged, _dbContext.Entry(second).State);
                },
                TimeSpan.FromSeconds(10)
            );

            promptRelease.TrySetResult(null);

            component.WaitForAssertion(
                () =>
                {
                    _metadataChanger
                        .Received(1)
                        .ChangeMangaTitle(
                            Arg.Any<Manga>(),
                            "New Title",
                            Arg.Any<bool>(),
                            Arg.Any<CancellationToken>(),
                            Arg.Any<IProgress<MangaRenameProgress>>()
                        );
                    Manga first = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("New Title", first.PrimaryTitle);
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                },
                TimeSpan.FromSeconds(10)
            );
        }
        finally
        {
            promptRelease.TrySetResult(null);
        }

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("New Title", persisted.PrimaryTitle);
    }

    [Fact]
    public async Task Mangas_RowEdit_ShouldUpscaleOnly_IsPersistedAndContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "Old Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                using ApplicationDbContext verify = _testDb.CreateContext();
                Manga persisted = verify.MangaSeries.AsNoTracking().Single(m => m.Id == 1);
                Assert.True(persisted.ShouldUpscale);
                Assert.Equal("Old Title", persisted.PrimaryTitle);
            },
            TimeSpan.FromSeconds(10)
        );

        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task Mangas_RowEditCancelQueued_SameRowReEditAndCancelLeavesTrackerClean()
    {
        await SeedMangaAsync(shouldUpscale: false);

        IRenderedComponent<Mangas> component = RenderMangas();
        await OpenRowEditorAsync(component, "Old Title");
        await component.InvokeAsync(() =>
            component
                .FindComponents<MudTextField<string>>()
                .Last()
                .Instance.ValueChanged.InvokeAsync("New Title")
        );
        await component.InvokeAsync(() =>
            component
                .FindComponents<MudCheckBox<bool?>>()
                .Last()
                .Instance.ValueChanged.InvokeAsync(true)
        );

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
        (Task holder, TaskCompletionSource<bool> releaseGate) = await HoldGateAsync(gate, ct);
        try
        {
            IElement? firstCancelButton = FindCancelEditButton(component);
            Assert.NotNull(firstCancelButton);
            await component.InvokeAsync(() => firstCancelButton!.Click(new MouseEventArgs()));

            // The restore is queued behind the held gate, so the row still shows the
            // cancelled edit's values.
            Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
            Assert.Equal("New Title", tracked.PrimaryTitle);

            // Re-open the same row while the restore is still queued, change the editor, then
            // cancel this second session before the first restore can run.
            await OpenRowEditorAsync(component, "New Title");
            await component.InvokeAsync(() =>
                component
                    .FindComponents<MudTextField<string>>()
                    .Last()
                    .Instance.ValueChanged.InvokeAsync("Third Title")
            );
            IElement? secondCancelButton = FindCancelEditButton(component);
            Assert.NotNull(secondCancelButton);
            await component.InvokeAsync(() => secondCancelButton!.Click(new MouseEventArgs()));
        }
        finally
        {
            releaseGate.TrySetResult(true);
        }

        await holder.WaitAsync(TimeSpan.FromSeconds(10), ct);
        component.WaitForAssertion(
            () =>
            {
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify.MangaSeries.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.False(persisted.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowEditCancelQueued_SameRowReEditKeepsNewEditsUntilCancel()
    {
        await SeedMangaAsync(shouldUpscale: false);

        IRenderedComponent<Mangas> component = RenderMangas();
        await OpenRowEditorAsync(component, "Old Title");
        await component.InvokeAsync(() =>
            component
                .FindComponents<MudTextField<string>>()
                .Last()
                .Instance.ValueChanged.InvokeAsync("New Title")
        );
        await component.InvokeAsync(() =>
            component
                .FindComponents<MudCheckBox<bool?>>()
                .Last()
                .Instance.ValueChanged.InvokeAsync(true)
        );

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
        (Task holder, TaskCompletionSource<bool> releaseGate) = await HoldGateAsync(gate, ct);
        try
        {
            IElement? firstCancelButton = FindCancelEditButton(component);
            Assert.NotNull(firstCancelButton);
            await component.InvokeAsync(() => firstCancelButton!.Click(new MouseEventArgs()));

            await OpenRowEditorAsync(component, "New Title");
            await component.InvokeAsync(() =>
                component
                    .FindComponents<MudTextField<string>>()
                    .Last()
                    .Instance.ValueChanged.InvokeAsync("Third Title")
            );
        }
        finally
        {
            releaseGate.TrySetResult(true);
        }

        await holder.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // The queued restore must not overwrite the field the newer editor changed, while restoring
        // the newer editor's untouched field from the cancelled edit's baseline.
        component.WaitForAssertion(
            () =>
            {
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Third Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Assert.True(_dbContext.Entry(tracked).Property(m => m.PrimaryTitle).IsModified);
                Assert.False(_dbContext.Entry(tracked).Property(m => m.ShouldUpscale).IsModified);
            },
            TimeSpan.FromSeconds(10)
        );

        IElement? secondCancelButton = FindCancelEditButton(component);
        Assert.NotNull(secondCancelButton);
        await component.InvokeAsync(() => secondCancelButton!.Click(new MouseEventArgs()));

        component.WaitForAssertion(
            () =>
            {
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task Mangas_RowRename_PreflightThrowsAfterSameRowReEdit_ReconcilesReplacedSession()
    {
        await SeedMangaAsync(shouldUpscale: false);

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

        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);
            await promptStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );

            // Start a newer edit on the same row while the first commit is still awaiting its
            // preflight prompt, then fail that preflight.
            await OpenRowEditorAsync(component, "New Title");
            promptRelease.TrySetException(new InvalidOperationException("preflight boom"));

            component.WaitForAssertion(
                () =>
                {
                    _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                    Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("Old Title", tracked.PrimaryTitle);
                    Assert.False(tracked.ShouldUpscale);
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                },
                TimeSpan.FromSeconds(10)
            );
        }
        finally
        {
            if (!promptRelease.Task.IsCompleted)
            {
                promptRelease.TrySetException(
                    new InvalidOperationException("test teardown preflight failure")
                );
            }
        }

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.False(persisted.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_PreCommitFailure_PreservesPendingAlternativeTitleEdits()
    {
        await SeedMangaAsync(shouldUpscale: false);
        _dbContext.MangaAlternativeTitles.Add(
            new MangaAlternativeTitle { MangaId = 1, Title = "Existing Alt" }
        );
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _dbContext.ChangeTracker.Clear();

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga tracked = await _dbContext
            .MangaSeries.Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, ct);
        MangaAlternativeTitle toDelete = tracked.OtherTitles.Single(t => t.Title == "Existing Alt");
        tracked.OtherTitles.Remove(toDelete);
        var draft = new MangaAlternativeTitle
        {
            Title = "Unsaved Draft",
            Manga = tracked,
            MangaId = tracked.Id,
        };
        tracked.OtherTitles.Add(draft);
        _dbContext.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Deleted, _dbContext.Entry(toDelete).State);
        Assert.Equal(EntityState.Added, _dbContext.Entry(draft).State);

        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromException<RenameResult?>(new InvalidOperationException("preflight boom"))
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Assert.Equal(EntityState.Unchanged, _dbContext.Entry(tracked).State);
            },
            TimeSpan.FromSeconds(10)
        );

        // The failed row rename did not touch the title transaction, so pending alternative-title
        // drafts and deletions on the shared context survive intact.
        Assert.Contains(draft, tracked.OtherTitles);
        Assert.Equal(EntityState.Added, _dbContext.Entry(draft).State);
        Assert.DoesNotContain(toDelete, tracked.OtherTitles);
        Assert.Equal(EntityState.Deleted, _dbContext.Entry(toDelete).State);
        Assert.False(_dbContext.Entry(tracked).Property(m => m.PrimaryTitle).IsModified);
        Assert.False(_dbContext.Entry(tracked).Property(m => m.ShouldUpscale).IsModified);

        await using ApplicationDbContext verify = _testDb.CreateContext();
        List<string> persistedTitles = await verify
            .MangaAlternativeTitles.AsNoTracking()
            .Where(t => t.MangaId == 1)
            .Select(t => t.Title)
            .ToListAsync(ct);
        Assert.Equal(["Existing Alt"], persistedTitles);
    }

    [Fact]
    public async Task Mangas_RowRename_PostCommitFailure_ReconcilesCommittedAlternativeTitlesAndKeepsDraft()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();
        _dbContext.ChangeTracker.Clear();

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga tracked = await _dbContext
            .MangaSeries.Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, ct);
        var draft = new MangaAlternativeTitle
        {
            Title = "Unsaved Draft",
            Manga = tracked,
            MangaId = tracked.Id,
        };
        tracked.OtherTitles.Add(draft);
        _dbContext.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Added, _dbContext.Entry(draft).State);

        StubPostCommitFailure(new OperationCanceledException("post-commit cancellation"));

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
                Assert.Equal("New Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Assert.False(_dbContext.Entry(tracked).Property(m => m.PrimaryTitle).IsModified);
                Assert.False(_dbContext.Entry(tracked).Property(m => m.ShouldUpscale).IsModified);
            },
            TimeSpan.FromSeconds(10)
        );

        Assert.Contains(draft, tracked.OtherTitles);
        Assert.Equal(EntityState.Added, _dbContext.Entry(draft).State);
        MangaAlternativeTitle committedOldTitle = tracked.OtherTitles.Single(t =>
            t.Title == "Old Title"
        );
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(committedOldTitle).State);
        Assert.False(_dbContext.Entry(committedOldTitle).Property(t => t.Title).IsModified);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(tracked).State);
    }

    [Fact]
    public async Task Mangas_RowRename_RowDeletedDuringOperation_DetachesTrackedRowAndSelection()
    {
        await SeedMangaAsync(shouldUpscale: false);

        async Task<RenameResult> DeleteRowThenThrowAsync()
        {
            await Task.Run(async () =>
            {
                await using ApplicationDbContext backend = _testDb.CreateContext();
                Manga? persisted = await backend.MangaSeries.SingleOrDefaultAsync(
                    m => m.Id == 1,
                    CancellationToken.None
                );
                if (persisted is not null)
                {
                    backend.MangaSeries.Remove(persisted);
                    await backend.SaveChangesAsync(CancellationToken.None);
                }
            });
            throw new InvalidOperationException("row deleted during rename");
        }

        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(_ => DeleteRowThenThrowAsync());

        IRenderedComponent<Mangas> component = RenderMangas();
        component.WaitForAssertion(
            () =>
            {
                var selected =
                    (HashSet<Manga>)GetPrivateField(component.Instance, "selectedMangas");
                selected.Add(_dbContext.MangaSeries.Local.Single(m => m.Id == 1));
            },
            TimeSpan.FromSeconds(10)
        );

        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: row deleted during rename", Severity.Error);
                Assert.DoesNotContain(_dbContext.MangaSeries.Local, m => m.Id == 1);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.DoesNotContain(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title") || td.TextContent.Contains("New Title")
                );
                var selected =
                    (HashSet<Manga>)GetPrivateField(component.Instance, "selectedMangas");
                Assert.DoesNotContain(selected, m => m.Id == 1);
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Assert.Null(
            await verify
                .MangaSeries.AsNoTracking()
                .SingleOrDefaultAsync(m => m.Id == 1, CancellationToken.None)
        );
    }

    [Fact]
    public async Task Mangas_RowRename_PostCommitFailure_RefreshesExternallyModifiedScalars()
    {
        await SeedMangaAsync(shouldUpscale: false);

        async Task<RenameResult> ModifyScalarsThenThrowAsync()
        {
            await Task.Run(async () =>
            {
                await using ApplicationDbContext backend = _testDb.CreateContext();
                Manga persisted = await backend.MangaSeries.SingleAsync(
                    m => m.Id == 1,
                    CancellationToken.None
                );
                persisted.ShouldUpscale = true;
                persisted.Author = "External Author";
                await backend.SaveChangesAsync(CancellationToken.None);
            });
            throw new InvalidOperationException("external edit failure");
        }

        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(_ => ModifyScalarsThenThrowAsync());

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: external edit failure", Severity.Error);
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                Assert.True(tracked.ShouldUpscale);
                Assert.Equal("External Author", tracked.Author);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td => td.TextContent.Trim() == "True");
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.True(persisted.ShouldUpscale);
        Assert.Equal("External Author", persisted.Author);
    }

    [Fact]
    public async Task Mangas_RowRename_PostCommitTitleWithRolledBackChapter_ReconcilesPersistedChapter()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();

        async Task<RenameResult> CommitTitleOnlyThenThrowAsync(string newTitle)
        {
            await Task.Run(async () =>
            {
                await using ApplicationDbContext backend = _testDb.CreateContext();
                Manga persisted = await backend
                    .MangaSeries.Include(m => m.OtherTitles)
                    .SingleAsync(m => m.Id == 1, CancellationToken.None);
                persisted.ChangePrimaryTitle(newTitle, true);
                await backend.SaveChangesAsync(CancellationToken.None);
            });
            throw new OperationCanceledException("chapter phase rolled back");
        }

        _metadataChanger
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            )
            .Returns(call => CommitTitleOnlyThenThrowAsync(call.ArgAt<string>(1)));

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("New Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Chapter trackedChapter = _dbContext.Chapters.Local.Single(c => c.Id == 1);
                Assert.Equal("Old Title/Chapter 1.cbz", trackedChapter.RelativePath);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("New Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Chapter persistedChapter = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title/Chapter 1.cbz", persistedChapter.RelativePath);
    }

    [Fact]
    public async Task Mangas_RowRename_SuccessfulCommitDuringSameRowReEditKeepsCommittedScalars()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedSecondMangaAsync();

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
                Manga manga = call.ArgAt<Manga>(0);
                string newTitle = call.ArgAt<string>(1);
                manga.PrimaryTitle = newTitle;
                return Task.FromResult(RenameResult.Ok);
            });

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);
            await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Start a replacement edit on the same row while the first commit awaits the
            // collision prompt, then let the first commit finish its title transaction and save.
            await OpenRowEditorAsync(component, "New Title");
            promptRelease.TrySetResult(null);

            component.WaitForAssertion(
                () =>
                {
                    _metadataChanger
                        .Received(1)
                        .ChangeMangaTitle(
                            Arg.Any<Manga>(),
                            "New Title",
                            Arg.Any<bool>(),
                            Arg.Any<CancellationToken>(),
                            Arg.Any<IProgress<MangaRenameProgress>>()
                        );
                    Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("New Title", tracked.PrimaryTitle);
                    Assert.True(tracked.ShouldUpscale);
                    Assert.False(
                        _dbContext.Entry(tracked).Property(m => m.PrimaryTitle).IsModified
                    );
                    Assert.False(
                        _dbContext.Entry(tracked).Property(m => m.ShouldUpscale).IsModified
                    );
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                },
                TimeSpan.FromSeconds(10)
            );

            // Cancelling the replacement editor must not restore the pre-commit baseline.
            MethodInfo restoreOnCancel = typeof(Mangas).GetMethod(
                "RestoreOnCancel",
                BindingFlags.Instance | BindingFlags.NonPublic
            )!;
            Manga trackedForCancel = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
            await component.InvokeAsync(() =>
                restoreOnCancel.Invoke(component.Instance, new object[] { trackedForCancel })
            );

            component.WaitForAssertion(
                () =>
                {
                    Assert.Empty(
                        (System.Collections.ICollection)GetPrivateField(
                            component.Instance,
                            "_pendingRowRestores"
                        )
                    );
                    Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("New Title", tracked.PrimaryTitle);
                    Assert.True(tracked.ShouldUpscale);
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                    using ApplicationDbContext verify = _testDb.CreateContext();
                    Manga persisted = verify.MangaSeries.AsNoTracking().Single(m => m.Id == 1);
                    Assert.Equal("New Title", persisted.PrimaryTitle);
                    Assert.True(persisted.ShouldUpscale);
                },
                TimeSpan.FromSeconds(10)
            );
        }
        finally
        {
            promptRelease.TrySetResult(null);
        }
    }

    [Fact]
    public async Task Mangas_RowRename_PreflightFailureAfterReplacementCommitted_DoesNotRevertReplacementSave()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedSecondMangaAsync();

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

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);
            await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Replacement editor opens on the same row during the first commit's prompt. It
            // saves through its own commit before the stale preflight fails.
            await OpenRowEditorAsync(component, "New Title");
            IRenderedComponent<MudTextField<string>> titleField = component
                .FindComponents<MudTextField<string>>()
                .Last();
            await component.InvokeAsync(() =>
                titleField.Instance.ValueChanged.InvokeAsync("Old Title")
            );
            IRenderedComponent<MudCheckBox<bool?>> shouldUpscaleField = component
                .FindComponents<MudCheckBox<bool?>>()
                .Last();
            await component.InvokeAsync(() =>
                shouldUpscaleField.Instance.ValueChanged.InvokeAsync(true)
            );
            IElement? commitButton = component
                .FindAll("button")
                .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
            Assert.NotNull(commitButton);
            await component.InvokeAsync(() => commitButton!.Click(new MouseEventArgs()));

            component.WaitForAssertion(
                () =>
                {
                    using ApplicationDbContext verify = _testDb.CreateContext();
                    Manga persisted = verify.MangaSeries.AsNoTracking().Single(m => m.Id == 1);
                    Assert.Equal("Old Title", persisted.PrimaryTitle);
                    Assert.True(persisted.ShouldUpscale);
                    Assert.False((bool)GetPrivateField(component.Instance, "_isProcessing"));
                },
                TimeSpan.FromSeconds(10)
            );

            promptRelease.TrySetException(new InvalidOperationException("preflight boom"));

            component.WaitForAssertion(
                () =>
                {
                    _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                    Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("Old Title", tracked.PrimaryTitle);
                    Assert.True(tracked.ShouldUpscale);
                    Assert.False(
                        _dbContext.Entry(tracked).Property(m => m.PrimaryTitle).IsModified
                    );
                    Assert.False(
                        _dbContext.Entry(tracked).Property(m => m.ShouldUpscale).IsModified
                    );
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                },
                TimeSpan.FromSeconds(10)
            );
        }
        finally
        {
            if (!promptRelease.Task.IsCompleted)
            {
                promptRelease.TrySetException(
                    new InvalidOperationException("test teardown preflight failure")
                );
            }
        }

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedRow = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persistedRow.PrimaryTitle);
        Assert.True(persistedRow.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_PreCommitFailureAfterExternalAltTitleDelete_DropsDetachedGhost()
    {
        await SeedMangaAsync(shouldUpscale: false);
        _dbContext.MangaAlternativeTitles.AddRange(
            new MangaAlternativeTitle { MangaId = 1, Title = "Old Title" },
            new MangaAlternativeTitle { MangaId = 1, Title = "Existing Alt" }
        );
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _dbContext.ChangeTracker.Clear();

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga tracked = await _dbContext
            .MangaSeries.Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, ct);
        MangaAlternativeTitle ghost = tracked.OtherTitles.Single(t => t.Title == "Old Title");

        async Task<RenameResult?> DeleteAltTitleThenFailAsync()
        {
            await Task.Run(async () =>
            {
                await using ApplicationDbContext backend = _testDb.CreateContext();
                MangaAlternativeTitle row = await backend.MangaAlternativeTitles.SingleAsync(
                    t => t.MangaId == 1 && t.Title == "Old Title",
                    CancellationToken.None
                );
                backend.MangaAlternativeTitles.Remove(row);
                await backend.SaveChangesAsync(CancellationToken.None);
            });
            throw new InvalidOperationException("preflight boom");
        }

        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => DeleteAltTitleThenFailAsync());

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Assert.DoesNotContain(tracked.OtherTitles, t => ReferenceEquals(t, ghost));
                Assert.DoesNotContain(tracked.OtherTitles, t => t.Title == "Old Title");
                Assert.Contains(tracked.OtherTitles, t => t.Title == "Existing Alt");
                Assert.Equal(EntityState.Detached, _dbContext.Entry(ghost).State);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
            },
            TimeSpan.FromSeconds(10)
        );

        // ChangePrimaryTitle checks OtherTitles for the old title before adding it as an
        // alternative; a leftover detached ghost must not suppress the real addition.
        tracked.ChangePrimaryTitle("New Title", true);

        Assert.Equal("New Title", tracked.PrimaryTitle);
        Assert.Contains(tracked.OtherTitles, t =>
            t.Title == "Old Title" && !ReferenceEquals(t, ghost)
        );
        Assert.Contains(tracked.OtherTitles, t => t.Title == "Existing Alt");
        Assert.DoesNotContain(tracked.OtherTitles, t => ReferenceEquals(t, ghost));
    }

    private static async Task<(Task Holder, TaskCompletionSource<bool> Release)> HoldGateAsync(
        CircuitDbContextGate gate,
        CancellationToken ct
    )
    {
        var gateHeld = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseGate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task holder = Task.Run(
            async () =>
            {
                await gate.RunAsync(async () =>
                {
                    gateHeld.TrySetResult(true);
                    await releaseGate.Task;
                });
            },
            ct
        );
        await gateHeld.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        return (holder, releaseGate);
    }

    private static object GetPrivateField(object target, string name) =>
        target
            .GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(target)!;

    protected override async ValueTask DisposeAsyncCore()
    {
        // Run teardown on the thread pool: see ChapterListMergingTests for why resuming the
        // database drop on the renderer synchronization context can hang on PostgreSQL.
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
