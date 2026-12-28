using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using MangaIngestWithUpscaling.Components.MangaManagement.Chapters;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Services.Analysis;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

/// <summary>
/// The <see cref="ChapterList" /> permission surface: the <c>Disabled</c>/<c>UpscaleDisabled</c>
/// parameter matrix that the manga-level locks drive (any locking manga task maps to
/// <c>Disabled=true</c>; a delete lock additionally sets <c>UpscaleDisabled</c>), and the proof
/// that an unlocked mount still wires its inline row actions.
/// <para>
/// The matrix is verified directly on the parameters — the brief allows this when the full
/// details integration is heavy. Note the tree's semantics: a rename/merge lock maps to
/// <c>Disabled=true, UpscaleDisabled=false</c> and gates mutations and row editing only — the
/// row's upscale enqueue stays enabled under it; only <c>UpscaleDisabled</c> (the delete lock or
/// a caller save) disables the upscale controls.
/// </para>
/// </summary>
public class ChapterListLockPermissionsTests : BunitContext
{
    private TestDatabaseHelper.TestDbContext _testDb = null!;
    private ApplicationDbContext _dbContext = null!;
    private IChapterChangedNotifier _subChapterChangedNotifier = null!;
    private IChapterDeletion _subChapterDeletion = null!;
    private IDialogService _subDialogService = null!;
    private IFileSystem _subFileSystem = null!;
    private ILibraryIntegrityChecker _subLibraryIntegrityChecker = null!;
    private IMangaMetadataChanger _subMangaMetadataChanger = null!;
    private IChapterMergeCoordinator _subMergeCoordinator = null!;
    private IMetadataHandlingService _subMetadataHandler = null!;
    private IChapterMergeRevertService _subRevertService = null!;
    private ISnackbar _subSnackbar = null!;
    private ISplitApplicationService _subSplitApplicationService = null!;
    private ISplitProcessingService _subSplitProcessingService = null!;
    private ISplitProcessingCoordinator _subSplitProcessingCoordinator = null!;
    private ISplitProcessingStateManager _subSplitStateManager = null!;
    private IManualSplitService _subManualSplitService = null!;
    private ITaskQueue _subTaskQueue = null!;
    private IWebHostEnvironment _subWebHostEnvironment = null!;

    public ChapterListLockPermissionsTests()
    {
        _subMergeCoordinator = Substitute.For<IChapterMergeCoordinator>();
        _subRevertService = Substitute.For<IChapterMergeRevertService>();
        _subMetadataHandler = Substitute.For<IMetadataHandlingService>();
        _subFileSystem = Substitute.For<IFileSystem>();
        _subTaskQueue = Substitute.For<ITaskQueue>();
        _subChapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        _subChapterDeletion = Substitute.For<IChapterDeletion>();
        _subLibraryIntegrityChecker = Substitute.For<ILibraryIntegrityChecker>();
        _subMangaMetadataChanger = Substitute.For<IMangaMetadataChanger>();
        _subWebHostEnvironment = Substitute.For<IWebHostEnvironment>();
        _subSnackbar = Substitute.For<ISnackbar>();
        _subSplitApplicationService = Substitute.For<ISplitApplicationService>();
        _subSplitProcessingService = Substitute.For<ISplitProcessingService>();
        _subSplitProcessingCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        _subSplitStateManager = Substitute.For<ISplitProcessingStateManager>();
        _subManualSplitService = new MockManualSplitService();
        _subDialogService = Substitute.For<IDialogService>();

        _subWebHostEnvironment.EnvironmentName.Returns("Test");
        _subMetadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Test Series", "Test Chapter", "1")));
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subLibraryIntegrityChecker
            .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>())
            .Returns(false);
        _subSplitProcessingCoordinator
            .HasExistingApplyTaskAsync(
                Arg.Any<int>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(false);
        _subSplitProcessingCoordinator
            .EnqueueDetectionIfPlausibleAsync(
                Arg.Any<int>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(false);
        _subSplitStateManager
            .GetStateAsync(
                Arg.Any<int>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<ChapterSplitProcessingState?>(null));
        _subSplitStateManager
            .SetProcessingAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);

        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<ILogger<ChapterList>>(Substitute.For<ILogger<ChapterList>>());
        Services.AddSingleton(_dbContext);
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new TestContextFactory(() => _testDb.CreateContext())
        );
        Services.AddSingleton(_subMergeCoordinator);
        Services.AddSingleton(_subRevertService);
        Services.AddSingleton(_subMetadataHandler);
        Services.AddSingleton(_subWebHostEnvironment);
        Services.AddSingleton(_subTaskQueue);
        Services.AddSingleton(TaskQueueUiTestSupport.CreateSchedulerSubstitute());
        Services.AddSingleton(_subChapterChangedNotifier);
        Services.AddSingleton(_subChapterDeletion);
        Services.AddSingleton(_subLibraryIntegrityChecker);
        Services.AddSingleton(_subMangaMetadataChanger);
        Services.AddSingleton(_subSnackbar);
        Services.AddSingleton(_subSplitApplicationService);
        Services.AddSingleton(_subSplitProcessingService);
        Services.AddSingleton(_subSplitProcessingCoordinator);
        Services.AddSingleton(_subSplitStateManager);
        Services.AddSingleton(_subManualSplitService);
        Services.AddSingleton(_subDialogService);
        Services.AddSingleton(_subFileSystem);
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

    // ────────────────────────────── seeding ──────────────────────────────

    private async Task<Manga> CreateTestDataAsync()
    {
        UpscalerProfile profile = new()
        {
            Name = "Test Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.UpscalerProfiles.Add(profile);
        await _dbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        Library library = new()
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
            UpscalerProfileId = profile.Id,
            UpscalerProfile = profile,
        };
        Manga manga = new()
        {
            PrimaryTitle = "Test Manga",
            Library = library,
            LibraryId = library.Id,
        };
        List<Chapter> chapters =
        [
            new()
            {
                FileName = "Chapter 1.1.cbz",
                RelativePath = "Test Manga/Chapter 1.1.cbz",
                Manga = manga,
                MangaId = manga.Id,
            },
            new()
            {
                FileName = "Chapter 1.2.cbz",
                RelativePath = "Test Manga/Chapter 1.2.cbz",
                Manga = manga,
                MangaId = manga.Id,
            },
        ];
        manga.Chapters = chapters;

        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        return manga;
    }

    // ──────────────────────────── render helpers ─────────────────────────

    private IRenderedComponent<ChapterList> RenderChapterList(
        Manga manga,
        bool disabled = false,
        bool upscaleDisabled = false
    )
    {
        RenderFragment popover = builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
        };
        Render(popover);
        return Render<ChapterList>(parameters =>
        {
            parameters.Add(p => p.Manga, manga);
            parameters.Add(p => p.Disabled, disabled);
            parameters.Add(p => p.UpscaleDisabled, upscaleDisabled);
        });
    }

    private static async Task WaitForRowsAsync(IRenderedComponent<ChapterList> component)
    {
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal);
                Assert.Contains("Chapter 1.2.cbz", component.Markup, StringComparison.Ordinal);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    private static IElement FindRowButton(IRenderedComponent<ChapterList> component, string title)
    {
        IElement row = component
            .FindAll("tr")
            .First(tr =>
                tr.QuerySelectorAll("td").Any()
                && tr.TextContent.Contains("Chapter 1.1.cbz", StringComparison.Ordinal)
            );
        return row.QuerySelectorAll($"button[title='{title}']").Single();
    }

    private static bool IsDisabled(IElement button) =>
        button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled");

    private async Task WaitForTrackedStateAndIntegrityAsync(
        IRenderedComponent<ChapterList> component,
        CancellationToken ct
    )
    {
        await component
            .Instance.WaitForPendingOperationsAsync(ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);
        // Wait until the transition has started the integrity check, then wait for that
        // generation: it may be scheduled just after the reload completes.
        component.WaitForAssertion(
            () =>
                _subLibraryIntegrityChecker
                    .Received(1)
                    .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>()),
            TimeSpan.FromSeconds(10)
        );
        await component
            .Instance.WaitForIntegrityGenerationsAsync(ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    // ───────────────────────────── matrix tests ──────────────────────────

    [Fact]
    public async Task PermissionMatrix_CoversAllFourDisabledUpscaleDisabledCombinations()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga manga = await CreateTestDataAsync();

        IRenderedComponent<ChapterList> component = RenderChapterList(manga, disabled: true);
        try
        {
            await WaitForRowsAsync(component);

            // (Disabled=true, UpscaleDisabled=false) — the mapping of a queued rename/merge lock:
            // mutations are gated, but the upscale enqueue control stays enabled. Only a delete
            // lock (UpscaleDisabled=true) disables upscaling.
            component.WaitForAssertion(
                () =>
                {
                    Assert.False(IsDisabled(FindRowButton(component, "Upscale")));
                    Assert.True(IsDisabled(FindRowButton(component, "Delete chapter")));
                },
                TimeSpan.FromSeconds(10)
            );

            // (false, false) — unlocked: every row action is enabled.
            component.Render(p => p.Add(x => x.Disabled, false));
            await WaitForTrackedStateAndIntegrityAsync(component, ct);
            component.WaitForAssertion(
                () =>
                {
                    Assert.False(IsDisabled(FindRowButton(component, "Upscale")));
                    Assert.False(IsDisabled(FindRowButton(component, "Delete chapter")));
                },
                TimeSpan.FromSeconds(10)
            );

            // (false, true) — UpscaleDisabled gates the upscale action only; chapter mutations
            // stay enabled.
            component.Render(p => p.Add(x => x.UpscaleDisabled, true));
            component.WaitForAssertion(
                () =>
                {
                    Assert.True(IsDisabled(FindRowButton(component, "Upscale")));
                    Assert.False(IsDisabled(FindRowButton(component, "Delete chapter")));
                },
                TimeSpan.FromSeconds(10)
            );

            // (true, true) — the mapping of a queued delete lock: everything is gated.
            component.Render(p => p.Add(x => x.Disabled, true));
            component.WaitForAssertion(
                () =>
                {
                    Assert.True(IsDisabled(FindRowButton(component, "Upscale")));
                    Assert.True(IsDisabled(FindRowButton(component, "Delete chapter")));
                },
                TimeSpan.FromSeconds(10)
            );
        }
        finally
        {
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task UnlockedMount_RowDeleteAction_IsWiredToTheConfirmationDialog()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga manga = await CreateTestDataAsync();
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<DialogOptions?>()
            )
            .Returns(Task.FromResult<bool?>(null));

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            await WaitForRowsAsync(component);
            await WaitForTrackedStateAndIntegrityAsync(component, ct);

            IElement deleteButton = FindRowButton(component, "Delete chapter");
            Assert.False(IsDisabled(deleteButton));

            await component.InvokeAsync(() => deleteButton.Click(new MouseEventArgs()));

            // The unlocked row action reaches its handler: the delete confirmation opens with
            // the page's texts; the null answer declines it, so nothing else runs.
            await _subDialogService
                .Received(1)
                .ShowMessageBoxAsync(
                    "Dialog_DeleteChapter_Title",
                    "Dialog_DeleteChapter_Content",
                    "Yes",
                    Arg.Any<string?>(),
                    "No",
                    Arg.Any<DialogOptions?>()
                );
            _ = _subChapterDeletion
                .DidNotReceive()
                .DeleteChapterAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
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
}
