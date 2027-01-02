using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.MangaManagement.Chapters;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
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
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class ChapterListConcurrencyTests : BunitContext
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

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
    private readonly RecordingLogger<ChapterList> _logger = new();

    public ChapterListConcurrencyTests()
    {
        SetupMocks();
        SetupDatabase();
        RegisterServices();
    }

    private void SetupMocks()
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
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use Xunit.TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
#pragma warning restore xUnit1051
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
    }

    private void SetupDatabase()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;
    }

    private void RegisterServices()
    {
        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<ILogger<ChapterList>>(_logger);
        Services.AddSingleton(_dbContext);
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new TestContextFactory(() => _testDb.CreateContext())
        );
        Services.AddSingleton(_subMergeCoordinator);
        Services.AddSingleton(_subRevertService);
        Services.AddSingleton(_subMetadataHandler);
        Services.AddSingleton(_subWebHostEnvironment);
        Services.AddSingleton(_subTaskQueue);
        Services.AddSingleton(sp => new UnifiedTaskScheduler(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0L, () => long.MaxValue),
            NullLogger<UnifiedTaskScheduler>.Instance
        ));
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

    private async Task<(Manga Manga, Library Library, List<Chapter> Chapters)> CreateTestDataAsync()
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
        return (manga, library, chapters);
    }

    private IRenderedComponent<ChapterList> RenderChapterList(Manga manga, bool disabled = false)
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
            if (disabled)
            {
                parameters.Add(p => p.Disabled, true);
            }
        });
    }

    [Fact]
    public async Task DisabledMount_RendersRowsThenTransitionToEnabledReloadsTrackedStateAndStartsIntegrity()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, _) = await CreateTestDataAsync();
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        var integrityStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subLibraryIntegrityChecker
            .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>())
            .Returns(call =>
            {
                integrityStarted.TrySetResult(true);
                return Task.FromResult(false);
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga, disabled: true);
        try
        {
            component.WaitForAssertion(
                () =>
                {
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal);
                    Assert.Contains("Chapter 1.2.cbz", component.Markup, StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10)
            );

            // A disabled mount reads a snapshot and must not touch the tracked merge cache or start
            // the integrity check until it becomes interactive.
            await _subMergeCoordinator
                .DidNotReceive()
                .GetPossibleMergeActionsAsync(
                    Arg.Any<List<Chapter>>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                );
            await _subLibraryIntegrityChecker
                .DidNotReceive()
                .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>());

            component.Render(p => p.Add(x => x.Disabled, false));

            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await integrityStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            component.WaitForAssertion(
                () =>
                {
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal);
                    Assert.Contains("Chapter 1.2.cbz", component.Markup, StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10)
            );
            await _subMergeCoordinator
                .Received(1)
                .GetPossibleMergeActionsAsync(
                    Arg.Any<List<Chapter>>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                );
            await _subLibraryIntegrityChecker
                .Received(1)
                .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>());
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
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

    private static void InvokePrivateVoid(object target, string methodName, params object[] args)
    {
        MethodInfo method = target.GetType().GetMethod(methodName, PrivateInstance)
            ?? throw new InvalidOperationException($"Missing method {methodName}");
        method.Invoke(target, args);
    }

    private static object GetPrivateField(object target, string name) =>
        target.GetType().GetField(name, PrivateInstance)!.GetValue(target)!;

    private static Task InvokePrivateTask(object target, string methodName, params object[] args)
    {
        MethodInfo method = target.GetType().GetMethod(methodName, PrivateInstance)
            ?? throw new InvalidOperationException($"Missing method {methodName}");
        return (Task)(
            method.Invoke(target, args)
            ?? throw new InvalidOperationException($"Method {methodName} returned null")
        );
    }

    [Fact]
    public async Task IntegrityCheck_WhenComponentDisposed_CancelsCheckAndDoesNotTouchContextOrLogError()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, _) = await CreateTestDataAsync();
        var started = new TaskCompletionSource<CancellationToken?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subLibraryIntegrityChecker
            .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>())
            .Returns(async call =>
            {
                started.TrySetResult((CancellationToken?)call[1]);
                bool changed = await release.Task;
                returned.TrySetResult();
                return changed;
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            CancellationToken? nullableToken = await started.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                ct
            );
            Assert.True(
                nullableToken.HasValue,
                "The integrity check must receive a cancellation token."
            );
            CancellationToken token = nullableToken ?? CancellationToken.None;
            Assert.False(token.IsCancellationRequested);

            component.Instance.Dispose();

            Assert.True(token.IsCancellationRequested);

            release.TrySetResult(true);
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
            _subSnackbar
                .DidNotReceive()
                .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
        }
        finally
        {
            release.TrySetResult(true);
            await component.Instance.WaitForIntegrityGenerationsAsync(ct);
        }
    }

    [Fact]
    public async Task LoadChapters_WhenDisposedDuringCanRevertRead_CancelsDisposalTokenAndStopsQuietly()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, _) = await CreateTestDataAsync();
        var started = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var blocked = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subRevertService
            .CanRevertChapterAsync(Arg.Any<Chapter>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                CancellationToken token = call.ArgAt<CancellationToken>(1);
                started.TrySetResult(token);
                token.Register(() => blocked.TrySetCanceled(token));
                return blocked.Task;
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            CancellationToken token = await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);

            component.Instance.Dispose();

            Assert.True(token.IsCancellationRequested);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
            _subSnackbar
                .DidNotReceive()
                .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
        }
        finally
        {
            component.Instance.Dispose();
            blocked.TrySetResult(false);
            await component.Instance.WaitForPendingOperationsAsync(ct);
            await component.Instance.WaitForIntegrityGenerationsAsync(ct);
        }
    }

    [Fact]
    public async Task InitialMergePossibilitiesUpdate_WhenDisposedWhileBlocked_CancelsDisposalTokenAndStopsQuietly()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, _) = await CreateTestDataAsync();
        var started = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var blocked = new TaskCompletionSource<MergeActionInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                CancellationToken token = call.ArgAt<CancellationToken>(2);
                started.TrySetResult(token);
                token.Register(() => blocked.TrySetCanceled(token));
                return blocked.Task;
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            CancellationToken token = await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);

            component.Instance.Dispose();

            Assert.True(token.IsCancellationRequested);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
            _subSnackbar
                .DidNotReceive()
                .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
        }
        finally
        {
            component.Instance.Dispose();
            blocked.TrySetResult(new MergeActionInfo());
            await component.Instance.WaitForPendingOperationsAsync(ct);
            await component.Instance.WaitForIntegrityGenerationsAsync(ct);
        }
    }

    [Fact]
    public async Task IntegrityReload_WhenDisposedDuringMergePossibilitiesUpdate_CancelsDisposalTokenAndStopsQuietly()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, _) = await CreateTestDataAsync();
        var started = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var blocked = new TaskCompletionSource<MergeActionInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int mergeCalls = 0;
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                if (Interlocked.Increment(ref mergeCalls) == 1)
                {
                    // Initial mount update returns immediately; only the integrity reload blocks.
                    return Task.FromResult(new MergeActionInfo());
                }

                CancellationToken token = call.ArgAt<CancellationToken>(2);
                started.TrySetResult(token);
                token.Register(() => blocked.TrySetCanceled(token));
                return blocked.Task;
            });
        _subLibraryIntegrityChecker
            .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>())
            .Returns(true);

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            CancellationToken token = await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(2, mergeCalls);
            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);

            component.Instance.Dispose();

            Assert.True(token.IsCancellationRequested);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
            _subSnackbar
                .DidNotReceive()
                .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
        }
        finally
        {
            component.Instance.Dispose();
            blocked.TrySetResult(new MergeActionInfo());
            await component.Instance.WaitForPendingOperationsAsync(ct);
            await component.Instance.WaitForIntegrityGenerationsAsync(ct);
        }
    }

    [Fact]
    public async Task IntegrityCheck_WhenLibraryChanged_ReloadsChaptersThroughGate()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        _subLibraryIntegrityChecker
            .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>())
            .Returns(async _ =>
            {
                await using ApplicationDbContext external = _testDb.CreateContext();
                Chapter? deleted = await external
                    .Chapters.Where(c => c.Id == chapters[0].Id)
                    .FirstOrDefaultAsync(ct);
                if (deleted is not null)
                {
                    external.Chapters.Remove(deleted);
                    await external.SaveChangesAsync(ct);
                }

                return true;
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            component.WaitForAssertion(
                () =>
                {
                    Assert.DoesNotContain(component.FindAll("tr"), row =>
                        row.TextContent.Contains("Chapter 1.1.cbz", StringComparison.Ordinal)
                    );
                    Assert.Contains(component.FindAll("tr"), row =>
                        row.TextContent.Contains("Chapter 1.2.cbz", StringComparison.Ordinal)
                    );
                },
                TimeSpan.FromSeconds(10)
            );

            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            await component.Instance.WaitForIntegrityGenerationsAsync(ct);
        }
    }

    [Fact]
    public async Task ApplySplits_WhileDialogIsOpen_GateIsReleasedAndConfirmStillQueuesApply()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        Chapter chapter = chapters[0];
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogResult = new TaskCompletionSource<bool?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<DialogOptions?>()
            )
            .Returns(_ =>
            {
                dialogStarted.TrySetResult(true);
                return dialogResult.Task;
            });
        var upscaleQueued = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subTaskQueue
            .EnqueueAsync(Arg.Any<UpscaleTask>())
            .Returns(_ =>
            {
                upscaleQueued.TrySetResult(true);
                return Task.CompletedTask;
            });
        var applyQueued = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subTaskQueue
            .EnqueueAsync(Arg.Any<ApplySplitsTask>())
            .Returns(_ =>
            {
                applyQueued.TrySetResult(true);
                return Task.CompletedTask;
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            // Wait for the initial async chapter load (chapterItems is empty until it finishes);
            // ApplySplits resolves the chapter against loaded items and would not find it.
            component.WaitForAssertion(
                () =>
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)
            );

            await component.InvokeAsync(() =>
                InvokePrivateVoid(component.Instance, "ApplySplits", chapter)
            );
            await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Task pending = component.Instance.WaitForPendingOperationsAsync(ct);
            Assert.False(pending.IsCompleted);

            // While the confirmation dialog is open another gated action must still complete.
            // UpscaleChapter now routes through UnifiedTaskScheduler.EnqueueUpscaleJobAsync
            // rather than ITaskQueue.EnqueueAsync.
            Task upscale = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "UpscaleChapter", chapter)
            );
            await upscale.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await using (ApplicationDbContext verifyDb = _testDb.CreateContext())
            {
                Assert.True(await verifyDb.TaskJobs.AnyAsync(j => j.Kind == "Upscale", ct));
            }
            Assert.False(pending.IsCompleted);
            await _subTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<ApplySplitsTask>());

            dialogResult.TrySetResult(true);
            await pending.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await applyQueued.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            await _subTaskQueue.Received(1).EnqueueAsync(Arg.Any<ApplySplitsTask>());
            await _subSplitStateManager
                .Received(1)
                .SetProcessingAsync(chapter.Id, Arg.Any<int>(), null, Arg.Any<CancellationToken>());
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            dialogResult.TrySetResult(true);
            await component.Instance.WaitForPendingOperationsAsync(ct);
        }
    }

    [Fact]
    public async Task DeleteChapterConfirm_WhileMessageBoxOpen_GateIsReleasedAndConfirmStillDeletes()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        Chapter chapter = chapters[0];
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogResult = new TaskCompletionSource<bool?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<DialogOptions?>()
            )
            .Returns(_ =>
            {
                dialogStarted.TrySetResult(true);
                return dialogResult.Task;
            });
        _subTaskQueue.EnqueueAsync(Arg.Any<UpscaleTask>()).Returns(Task.CompletedTask);
        _subChapterDeletion
            .DeleteChapterAsync(
                Arg.Any<Chapter>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromResult(
                    new ChapterDeletionResult(
                        ((Chapter)call[0]).Id,
                        true,
                        Array.Empty<ChapterFileDeletionResult>()
                    )
                )
            );

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            component.WaitForAssertion(
                () =>
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)
            );

            Task confirm = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "DeleteChapterConfirm", chapter)
            );
            await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // While the confirmation message box is open another gated action must still complete.
            Task upscale = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "UpscaleChapter", chapter)
            );
            await upscale.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await _subChapterDeletion
                .DidNotReceive()
                .DeleteChapterAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                );

            dialogResult.TrySetResult(true);
            await confirm.WaitAsync(TimeSpan.FromSeconds(10), ct);

            await _subChapterDeletion
                .Received(1)
                .DeleteChapterAsync(
                    Arg.Is<Chapter>(c => c.Id == chapter.Id),
                    true,
                    true,
                    Arg.Any<CancellationToken>()
                );
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            dialogResult.TrySetResult(true);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task MergeSelectedChapters_WhileLatestPromptOpen_GateIsReleasedAndConfirmStillMerges()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogResult = new TaskCompletionSource<bool?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<DialogOptions?>()
            )
            .Returns(_ =>
            {
                dialogStarted.TrySetResult(true);
                return dialogResult.Task;
            });
        _subTaskQueue.EnqueueAsync(Arg.Any<UpscaleTask>()).Returns(Task.CompletedTask);
        var mergeReceived = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use Xunit.TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                bool includeLatest = call.ArgAt<bool>(1);
                if (!includeLatest)
                {
                    return Task.FromResult(new MergeActionInfo());
                }

                return Task.FromResult(
                    new MergeActionInfo
                    {
                        NewMergeGroups =
                        {
                            {
                                "1",
                                new List<Chapter> { chapters[0], chapters[1] }
                            },
                        },
                    }
                );
            });
        _subMergeCoordinator
            .MergeSelectedChaptersAsync(Arg.Any<List<Chapter>>(), Arg.Any<bool>())
            .Returns(call =>
            {
                mergeReceived.TrySetResult(true);
                return Task.FromResult(new List<MergeInfo>());
            });
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use Xunit.TestContext.Current.CancellationToken

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            component.WaitForAssertion(
                () =>
                {
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal);
                    Assert.Contains("Chapter 1.2.cbz", component.Markup, StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10)
            );

            object selected = GetPrivateField(component.Instance, "selectedChapters");
            MethodInfo add = selected.GetType().GetMethod("Add")!;
            foreach (
                object item in (System.Collections.IEnumerable)GetPrivateField(
                    component.Instance,
                    "chapterItems"
                )
            )
            {
                add.Invoke(selected, new[] { item });
            }

            Task merge = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "MergeSelectedChapters")
            );
            await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // While the latest-chapter prompt is open another gated action must still complete.
            Task upscale = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "UpscaleChapter", chapters[0])
            );
            await upscale.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(mergeReceived.Task.IsCompleted);

            dialogResult.TrySetResult(true);
            await merge.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await mergeReceived.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            dialogResult.TrySetResult(true);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task ApplySplits_WhenDialogCancelled_DoesNotQueueApplyOrChangeState()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        Chapter chapter = chapters[0];
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogResult = new TaskCompletionSource<bool?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<DialogOptions?>()
            )
            .Returns(_ =>
            {
                dialogStarted.TrySetResult(true);
                return dialogResult.Task;
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            // Wait for the initial async chapter load (chapterItems is empty until it finishes);
            // ApplySplits resolves the chapter against loaded items and would not find it.
            component.WaitForAssertion(
                () =>
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)
            );

            await component.InvokeAsync(() =>
                InvokePrivateVoid(component.Instance, "ApplySplits", chapter)
            );
            await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            dialogResult.TrySetResult(false);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            await _subTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<ApplySplitsTask>());
            await _subSplitStateManager
                .DidNotReceive()
                .SetProcessingAsync(
                    Arg.Any<int>(),
                    Arg.Any<int>(),
                    Arg.Any<ApplicationDbContext?>(),
                    Arg.Any<CancellationToken>()
                );
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            dialogResult.TrySetResult(false);
            await component.Instance.WaitForPendingOperationsAsync(ct);
        }
    }

    [Fact]
    public async Task ManualSplit_WhenDialogConfirmed_ReloadsChaptersAndPicksUpNewSplitState()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        Chapter chapter = chapters[0];
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogResult = new TaskCompletionSource<DialogResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        IDialogReference dialogReference = Substitute.For<IDialogReference>();
        dialogReference.Result.Returns(dialogResult.Task);
        DialogOptions? capturedOptions = null;
        _subDialogService
            .ShowAsync<ManualSplitDialog>(
                Arg.Any<string>(),
                Arg.Any<DialogParameters>(),
                Arg.Any<DialogOptions>()
            )
            .Returns(call =>
            {
                capturedOptions = call.ArgAt<DialogOptions>(2);
                dialogStarted.TrySetResult(true);
                return dialogReference;
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            component.WaitForAssertion(
                () =>
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)
            );
            Assert.DoesNotContain("Pending", component.Markup, StringComparison.Ordinal);

            await component.InvokeAsync(() =>
                InvokePrivateVoid(component.Instance, "ManualSplit", chapter)
            );
            await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.NotNull(capturedOptions);
            Assert.False(capturedOptions.CloseButton);
            Assert.False(capturedOptions.BackdropClick);
            Assert.False(capturedOptions.CloseOnEscapeKey);
            Assert.False(capturedOptions.CloseOnNavigation);
            Task pending = component.Instance.WaitForPendingOperationsAsync(ct);
            Assert.False(pending.IsCompleted);

            await using (ApplicationDbContext external = _testDb.CreateContext())
            {
                external.ChapterSplitProcessingStates.Add(
                    new ChapterSplitProcessingState
                    {
                        ChapterId = chapter.Id,
                        Status = SplitProcessingStatus.Pending,
                    }
                );
                await external.SaveChangesAsync(ct);
            }

            dialogResult.TrySetResult(DialogResult.Ok(true));
            await pending.WaitAsync(TimeSpan.FromSeconds(10), ct);

            component.WaitForAssertion(
                () => Assert.Contains("Pending", component.Markup, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)
            );
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            dialogResult.TrySetResult(DialogResult.Cancel());
            await component.Instance.WaitForPendingOperationsAsync(ct);
        }
    }

    private static List<Chapter> GetCurrentTrackedChapters(
        IRenderedComponent<ChapterList> component
    )
    {
        var result = new List<Chapter>();
        foreach (
            object item in (System.Collections.IEnumerable)GetPrivateField(
                component.Instance,
                "chapterItems"
            )
        )
        {
            result.Add((Chapter)item.GetType().GetProperty("Chapter")!.GetValue(item)!);
        }
        return result;
    }

    private static void SelectChapterItems(
        IRenderedComponent<ChapterList> component,
        params int[] chapterIds
    )
    {
        object selected = GetPrivateField(component.Instance, "selectedChapters");
        MethodInfo add = selected.GetType().GetMethod("Add")!;
        var wanted = chapterIds.ToHashSet();
        foreach (
            object item in (System.Collections.IEnumerable)GetPrivateField(
                component.Instance,
                "chapterItems"
            )
        )
        {
            var chapter = (Chapter)item.GetType().GetProperty("Chapter")!.GetValue(item)!;
            if (wanted.Contains(chapter.Id))
            {
                add.Invoke(selected, new[] { item });
            }
        }
    }

    [Fact]
    public async Task DeleteChapterConfirm_WhenIntegrityReloadsRowsWhilePromptOpen_DeletesCurrentTrackedEntity()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        Chapter original = chapters[0];
        var checkStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var allowReload = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subLibraryIntegrityChecker
            .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>())
            .Returns(async _ =>
            {
                checkStarted.TrySetResult(true);
                return await allowReload.Task;
            });
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogResult = new TaskCompletionSource<bool?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<DialogOptions?>()
            )
            .Returns(_ =>
            {
                dialogStarted.TrySetResult(true);
                return dialogResult.Task;
            });
        Chapter? deletedChapter = null;
        _subChapterDeletion
            .DeleteChapterAsync(
                Arg.Any<Chapter>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                deletedChapter = (Chapter)call[0];
                return Task.FromResult(
                    new ChapterDeletionResult(
                        deletedChapter.Id,
                        true,
                        Array.Empty<ChapterFileDeletionResult>()
                    )
                );
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            component.WaitForAssertion(
                () =>
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)
            );

            Task confirm = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "DeleteChapterConfirm", original)
            );
            await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // The integrity path runs while the prompt is open and replaces the tracked graph.
            allowReload.TrySetResult(true);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(EntityState.Detached, _dbContext.Entry(original).State);

            dialogResult.TrySetResult(true);
            await confirm.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.NotNull(deletedChapter);
            Assert.Equal(original.Id, deletedChapter!.Id);
            Assert.NotSame(original, deletedChapter);
            // The deletion used the reloaded row, so reconciliation detached that row and removed
            // it from the current tracked collection instead of leaving the fresh row behind.
            Assert.Equal(EntityState.Detached, _dbContext.Entry(deletedChapter).State);
            Assert.DoesNotContain(deletedChapter, manga.Chapters);
            Assert.DoesNotContain(GetCurrentTrackedChapters(component), c => c.Id == original.Id);
            component.Render();
            component.WaitForAssertion(
                () =>
                    Assert.DoesNotContain(component.FindAll("tr"), row =>
                        row.TextContent.Contains("Chapter 1.1.cbz", StringComparison.Ordinal)
                    ),
                TimeSpan.FromSeconds(10)
            );
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            allowReload.TrySetResult(false);
            dialogResult.TrySetResult(false);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task DeleteChapterConfirm_WhenRowDisappearsWhilePromptOpen_ShowsInfoAndSkipsDeletion()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        Chapter original = chapters[0];
        var checkStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var allowDelete = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subLibraryIntegrityChecker
            .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>())
            .Returns(async _ =>
            {
                checkStarted.TrySetResult(true);
                await allowDelete.Task;
                await using ApplicationDbContext external = _testDb.CreateContext();
                Chapter? deleted = await external
                    .Chapters.Where(c => c.Id == original.Id)
                    .FirstOrDefaultAsync(ct);
                if (deleted is not null)
                {
                    external.Chapters.Remove(deleted);
                    await external.SaveChangesAsync(ct);
                }
                return true;
            });
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogResult = new TaskCompletionSource<bool?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<DialogOptions?>()
            )
            .Returns(_ =>
            {
                dialogStarted.TrySetResult(true);
                return dialogResult.Task;
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            component.WaitForAssertion(
                () =>
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)
            );

            Task confirm = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "DeleteChapterConfirm", original)
            );
            await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            allowDelete.TrySetResult(true);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            dialogResult.TrySetResult(true);
            await confirm.WaitAsync(TimeSpan.FromSeconds(10), ct);

            await _subChapterDeletion
                .DidNotReceive()
                .DeleteChapterAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                );
            _subSnackbar.Received().Add("Snackbar_ChaptersNoLongerExist", Severity.Info);
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            allowDelete.TrySetResult(false);
            dialogResult.TrySetResult(false);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task RevertSelectedMergedChapters_WhenIntegrityReloadsRowsWhilePromptOpen_UsesCurrentTrackedEntities()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        Chapter original = chapters[0];
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use Xunit.TestContext.Current.CancellationToken
        _subRevertService
            .CanRevertChapterAsync(Arg.Any<Chapter>(), Arg.Any<CancellationToken>())
            .Returns(true);
#pragma warning restore xUnit1051
        var checkStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var allowReload = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subLibraryIntegrityChecker
            .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>())
            .Returns(async _ =>
            {
                checkStarted.TrySetResult(true);
                return await allowReload.Task;
            });
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogResult = new TaskCompletionSource<bool?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<DialogOptions?>()
            )
            .Returns(_ =>
            {
                dialogStarted.TrySetResult(true);
                return dialogResult.Task;
            });
        Chapter? reverted = null;
        _subRevertService
            .RevertMergedChapterAsync(Arg.Any<Chapter>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                reverted = (Chapter)call[0];
                return Task.FromResult(new List<Chapter>());
            });

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            component.WaitForAssertion(
                () =>
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)
            );
            SelectChapterItems(component, original.Id);

            Task revert = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "RevertSelectedMergedChapters")
            );
            await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            allowReload.TrySetResult(true);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(EntityState.Detached, _dbContext.Entry(original).State);

            dialogResult.TrySetResult(true);
            await revert.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Chapter current = manga.Chapters.Single(c => c.Id == original.Id);
            Assert.NotNull(reverted);
            Assert.Equal(original.Id, reverted!.Id);
            Assert.NotSame(original, reverted);
            Assert.Same(current, reverted);
            Assert.NotEqual(EntityState.Detached, _dbContext.Entry(reverted).State);
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            allowReload.TrySetResult(false);
            dialogResult.TrySetResult(false);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task MergeSelectedChapters_WhenIntegrityReloadsRowsWhilePromptOpen_MergesCurrentTrackedEntities()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        Chapter original1 = chapters[0];
        Chapter original2 = chapters[1];
        var checkStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var allowReload = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subLibraryIntegrityChecker
            .CheckIntegrity(Arg.Any<Manga>(), Arg.Any<CancellationToken?>())
            .Returns(async _ =>
            {
                checkStarted.TrySetResult(true);
                return await allowReload.Task;
            });
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var dialogResult = new TaskCompletionSource<bool?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<DialogOptions?>()
            )
            .Returns(_ =>
            {
                dialogStarted.TrySetResult(true);
                return dialogResult.Task;
            });
        List<Chapter>? mergedInput = null;
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use Xunit.TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                if (!call.ArgAt<bool>(1))
                {
                    return Task.FromResult(new MergeActionInfo());
                }

                var input = call.ArgAt<List<Chapter>>(0);
                return Task.FromResult(new MergeActionInfo { NewMergeGroups = { { "1", input } } });
            });
        _subMergeCoordinator
            .MergeSelectedChaptersAsync(Arg.Any<List<Chapter>>(), Arg.Any<bool>())
            .Returns(call =>
            {
                mergedInput = call.ArgAt<List<Chapter>>(0);
                return Task.FromResult(new List<MergeInfo>());
            });
#pragma warning restore xUnit1051

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            component.WaitForAssertion(
                () =>
                {
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal);
                    Assert.Contains("Chapter 1.2.cbz", component.Markup, StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10)
            );
            SelectChapterItems(component, original1.Id, original2.Id);

            Task merge = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "MergeSelectedChapters")
            );
            await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            allowReload.TrySetResult(true);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(EntityState.Detached, _dbContext.Entry(original1).State);
            Assert.Equal(EntityState.Detached, _dbContext.Entry(original2).State);

            dialogResult.TrySetResult(true);
            await merge.WaitAsync(TimeSpan.FromSeconds(10), ct);

            List<Chapter> current = GetCurrentTrackedChapters(component);
            Assert.NotNull(mergedInput);
            Assert.Equal(2, mergedInput!.Count);
            Assert.All(mergedInput, chapter => Assert.Contains(chapter, current));
            Assert.DoesNotContain(mergedInput, chapter => ReferenceEquals(chapter, original1));
            Assert.DoesNotContain(mergedInput, chapter => ReferenceEquals(chapter, original2));
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            allowReload.TrySetResult(false);
            dialogResult.TrySetResult(false);
            await component
                .Instance.WaitForPendingOperationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task UserInitiatedMergeSelected_UsesNonDisposalTokenForMergeQueries()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        (Manga manga, _, List<Chapter> chapters) = await CreateTestDataAsync();
        var userTokens = new List<CancellationToken>();
        bool captureUserTokens = false;
        var initialMergeQuery = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use Xunit.TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                if (!captureUserTokens)
                {
                    if (call.ArgAt<bool>(1))
                    {
                        initialMergeQuery.TrySetResult(true);
                    }
                }
                else
                {
                    lock (userTokens)
                    {
                        userTokens.Add(call.ArgAt<CancellationToken>(2));
                    }
                }

                return Task.FromResult(new MergeActionInfo());
            });
#pragma warning restore xUnit1051

        IRenderedComponent<ChapterList> component = RenderChapterList(manga);
        try
        {
            await initialMergeQuery.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            component.WaitForAssertion(
                () =>
                {
                    Assert.Contains("Chapter 1.1.cbz", component.Markup, StringComparison.Ordinal);
                    Assert.Contains("Chapter 1.2.cbz", component.Markup, StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10)
            );
            await component
                .Instance.WaitForIntegrityGenerationsAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            captureUserTokens = true;
            SelectChapterItems(component, chapters[0].Id, chapters[1].Id);
            await component
                .InvokeAsync(() => InvokePrivateTask(component.Instance, "MergeSelectedChapters"))
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.NotEmpty(userTokens);
            component.Instance.Dispose();

            foreach (CancellationToken token in userTokens)
            {
                Assert.False(
                    token.IsCancellationRequested,
                    "User-initiated merge queries must not observe the component's disposal token."
                );
            }
        }
        finally
        {
            component.Instance.Dispose();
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
