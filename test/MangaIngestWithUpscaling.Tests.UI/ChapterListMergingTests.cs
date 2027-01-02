using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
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
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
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

public class ChapterListMergingTests : BunitContext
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
    private readonly RecordingLogger<ChapterList> _chapterListLogger = new();

    public ChapterListMergingTests()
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
        _subManualSplitService = new MockManualSplitService(); // Use real mock implementation
        _subDialogService = Substitute.For<IDialogService>();

        // Setup common mock behaviors
        _subWebHostEnvironment.EnvironmentName.Returns("Test");
        _subMetadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Test Series", "Test Chapter", "1")));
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
        Services.AddSingleton<ILogger<ChapterList>>(_chapterListLogger);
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

        // Setup MudBlazor JavaScript interop with comprehensive coverage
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

    private async Task<(Manga manga, Library library, List<Chapter> chapters)> CreateTestDataAsync()
    {
        var library = new Library
        {
            Id = 1,
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
        };

        var manga = new Manga
        {
            Id = 1,
            PrimaryTitle = "Test Manga",
            Library = library,
            LibraryId = library.Id,
        };

        var chapters = new List<Chapter>
        {
            new()
            {
                Id = 1,
                FileName = "Chapter 1.1.cbz",
                RelativePath = "Test Manga/Chapter 1.1.cbz",
                Manga = manga,
                MangaId = manga.Id,
                IsUpscaled = false,
            },
            new()
            {
                Id = 2,
                FileName = "Chapter 1.2.cbz",
                RelativePath = "Test Manga/Chapter 1.2.cbz",
                Manga = manga,
                MangaId = manga.Id,
                IsUpscaled = false,
            },
            new()
            {
                Id = 3,
                FileName = "Chapter 2.cbz",
                RelativePath = "Test Manga/Chapter 2.cbz",
                Manga = manga,
                MangaId = manga.Id,
                IsUpscaled = false,
            },
        };

        manga.Chapters = chapters;

        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.AddRange(chapters);
        await _dbContext.SaveChangesAsync();

        return (manga, library, chapters);
    }

    [Fact]
    public async Task ChapterList_ShouldRenderChapters()
    {
        // Arrange
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        // Setup merge coordinator to return no merge possibilities initially
        var mergeInfo = new MergeActionInfo();
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(mergeInfo);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Act
        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Assert
        Assert.NotNull(component);

        // Check that the component renders without throwing
        IElement mudTable = component.Find("div.mud-table");
        Assert.NotNull(mudTable);
    }

    [Fact]
    public async Task ChapterList_WithMergePossibilities_ShouldEnableMergeButton()
    {
        // Arrange
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        // Setup merge coordinator to return merge possibilities
        var mergeInfo = new MergeActionInfo
        {
            NewMergeGroups = new Dictionary<string, List<Chapter>>
            {
                {
                    "1",
                    new List<Chapter> { chapters[0], chapters[1] }
                },
            },
        };
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(mergeInfo);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Act
        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Assert
        IEnumerable<IElement> mergeButtons = component
            .FindAll("button")
            .Where(b => b.TextContent.Contains("Merge Selected"));

        Assert.True(mergeButtons.Any(), "Should have a merge button");
    }

    [Fact]
    public async Task ChapterList_WithMergedChapter_ShouldShowRevertButton()
    {
        // Arrange
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        // Create a merged chapter info record
        var mergedChapterInfo = new MergedChapterInfo
        {
            ChapterId = chapters[0].Id,
            MergedChapterNumber = "1",
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 1.1.cbz",
                    PageNames = new List<string> { "page1.jpg" },
                },
                new()
                {
                    FileName = "Chapter 1.2.cbz",
                    PageNames = new List<string> { "page2.jpg" },
                },
            },
            CreatedAt = DateTime.UtcNow,
        };

        _dbContext.MergedChapterInfos.Add(mergedChapterInfo);
        await _dbContext.SaveChangesAsync(CancellationToken.None);

        // Setup revert service to indicate chapter can be reverted
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subRevertService
            .CanRevertChapterAsync(chapters[0], Arg.Any<CancellationToken>())
            .Returns(true);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Setup merge coordinator
        var mergeInfo = new MergeActionInfo();
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(mergeInfo);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Act
        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Assert
        IEnumerable<IElement> revertButtons = component
            .FindAll("button")
            .Where(b => b.TextContent.Contains("Revert Selected"));

        Assert.True(revertButtons.Any(), "Should have a revert button");
    }

    [Fact]
    public async Task PerformMerge_ShouldCallMergeCoordinator()
    {
        // Arrange
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        var mergeInfo = new MergeActionInfo
        {
            NewMergeGroups = new Dictionary<string, List<Chapter>>
            {
                {
                    "1",
                    new List<Chapter> { chapters[0], chapters[1] }
                },
            },
        };

#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(mergeInfo);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        var completedMerges = new List<MergeInfo>
        {
            new(
                CreateFoundChapter("Chapter 1.cbz", "1"),
                new List<OriginalChapterPart>
                {
                    new()
                    {
                        FileName = "Chapter 1.1.cbz",
                        PageNames = new List<string> { "page1.jpg" },
                    },
                    new()
                    {
                        FileName = "Chapter 1.2.cbz",
                        PageNames = new List<string> { "page2.jpg" },
                    },
                },
                "1"
            ),
        };

#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .MergeSelectedChaptersAsync(Arg.Any<List<Chapter>>(), Arg.Any<bool>())
            .Returns(completedMerges);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Setup the merged chapter to be found in database after merge
        Chapter mergedChapter = chapters[0]; // First chapter becomes the merged one
        mergedChapter.FileName = "Chapter 1.cbz";

        // Setup revert service to indicate the merged chapter can be reverted
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subRevertService
            .CanRevertChapterAsync(mergedChapter, Arg.Any<CancellationToken>())
            .Returns(true);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Act
        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Assert
        Assert.NotNull(component);

        // Verify merge coordinator was called for getting possibilities. The component loads
        // chapters asynchronously, so wait for the call instead of asserting immediately.
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        component.WaitForAssertion(() =>
            _subMergeCoordinator
                .Received()
                .GetPossibleMergeActionsAsync(
                    Arg.Any<List<Chapter>>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                )
        );
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        // Run the whole teardown on the thread pool: bUnit's service-provider disposal (which
        // disposes the shared ApplicationDbContext) and the database drop both resume async
        // continuations, and resuming them on the renderer's synchronization context can deadlock -
        // the same reason TestDatabaseFactory.Create runs on the thread pool. A thread-pool thread
        // has no synchronization context, so nothing posts back to the renderer.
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

    [Fact]
    public async Task ChapterList_AfterMerge_ShouldShowOnlyRevertButtonNotBoth()
    {
        // Arrange - This tests the bug fix for both merge and revert buttons being shown simultaneously
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        // Create a merged chapter (simulating the state after a successful merge)
        var mergedChapterInfo = new MergedChapterInfo
        {
            ChapterId = chapters[0].Id,
            MergedChapterNumber = "1",
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 1.1.cbz",
                    PageNames = new List<string> { "page1.jpg" },
                },
                new()
                {
                    FileName = "Chapter 1.2.cbz",
                    PageNames = new List<string> { "page2.jpg" },
                },
            },
            CreatedAt = DateTime.UtcNow,
        };

        _dbContext.MergedChapterInfos.Add(mergedChapterInfo);
        await _dbContext.SaveChangesAsync(CancellationToken.None);

        // Setup revert service to indicate this chapter can be reverted (it's merged)
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subRevertService
            .CanRevertChapterAsync(chapters[0], Arg.Any<CancellationToken>())
            .Returns(true);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Setup merge coordinator to return NO merge possibilities for the merged chapter
        // (merged chapters should not be mergeable)
        var mergeInfo = new MergeActionInfo(); // Empty - no merge possibilities
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(mergeInfo);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Act
        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Assert - Check that revert button exists
        IEnumerable<IElement> revertButtons = component
            .FindAll("button")
            .Where(b => b.TextContent.Contains("Revert"));
        Assert.True(revertButtons.Any(), "Should have a revert button for merged chapter");

        // Assert - Check that merge buttons are disabled/not available for merged chapters
        // The "Merge Selected" button should be disabled when merged chapters are selected
        IEnumerable<IElement> mergeButtons = component
            .FindAll("button")
            .Where(b => b.TextContent.Contains("Merge Selected"));

        if (mergeButtons.Any())
        {
            // If merge button exists, it should be disabled when merged chapter is selected
            IElement mergeButton = mergeButtons.First();
            Assert.True(
                mergeButton.HasAttribute("disabled")
                    || mergeButton.ClassList.Contains("mud-disabled"),
                "Merge button should be disabled when merged chapters are selected"
            );
        }

        // Test individual row buttons - merged chapter should show revert but not merge
        IEnumerable<IElement> mergedChapterRows = component
            .FindAll("tr")
            .Where(tr => tr.TextContent.Contains("Chapter 1.1.cbz")); // This is our merged chapter

        foreach (IElement row in mergedChapterRows)
        {
            IEnumerable<IElement> rowMergeButtons = row.QuerySelectorAll("button")
                .Where(b => b.GetAttribute("title")?.Contains("Merge") == true);
            IEnumerable<IElement> rowRevertButtons = row.QuerySelectorAll("button")
                .Where(b => b.GetAttribute("title")?.Contains("Revert") == true);

            Assert.Empty(rowMergeButtons); // No merge button for merged chapter
            Assert.NotEmpty(rowRevertButtons); // Should have revert button for merged chapter
        }
    }

    [Fact]
    public async Task ChapterList_AfterRevert_ShouldRestoreMergeButtonsOnParts()
    {
        // Arrange - This tests the bug fix for missing merge buttons after revert
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        // Test the scenario where individual chapters should be mergeable
        // Setup merge coordinator to indicate chapters can be merged
        var mergeInfo = new MergeActionInfo
        {
            NewMergeGroups = new Dictionary<string, List<Chapter>>
            {
                {
                    "1",
                    new List<Chapter> { chapters[0], chapters[1] }
                },
            },
        };

#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(mergeInfo);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Chapters are NOT merged, so revert service should return false
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subRevertService
            .CanRevertChapterAsync(Arg.Any<Chapter>(), Arg.Any<CancellationToken>())
            .Returns(false);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Act
        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Assert - Check that merge possibilities service is called (indicates caching system works).
        // Wait for the asynchronous chapter load to complete first.
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        component.WaitForAssertion(() =>
            _subMergeCoordinator
                .Received()
                .GetPossibleMergeActionsAsync(
                    Arg.Any<List<Chapter>>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                )
        );
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Check that merge buttons exist in the UI
        IEnumerable<IElement> mergeButtons = component
            .FindAll("button")
            .Where(b => b.TextContent.Contains("Merge Selected"));

        Assert.True(
            mergeButtons.Any(),
            "Should have merge buttons available when merge possibilities exist"
        );
    }

    [Fact]
    public async Task ChapterList_MergePossibilitiesCache_ShouldInvalidateAfterOperations()
    {
        // Arrange - Test that merge possibilities are properly calculated
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        var mergeInfo = new MergeActionInfo
        {
            NewMergeGroups = new Dictionary<string, List<Chapter>>
            {
                {
                    "1",
                    new List<Chapter> { chapters[0], chapters[1] }
                },
            },
        };

#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(mergeInfo);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Act
        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Assert - Verify that the component properly calls the merge coordinator for possibilities.
        // Wait for the asynchronous chapter load to complete first.
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        component.WaitForAssertion(() =>
            _subMergeCoordinator
                .Received()
                .GetPossibleMergeActionsAsync(
                    Arg.Any<List<Chapter>>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                )
        );
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Test that merge button exists when there are merge possibilities
        IEnumerable<IElement> mergeButtons = component
            .FindAll("button")
            .Where(b => b.TextContent.Contains("Merge Selected"));

        Assert.True(mergeButtons.Any(), "Should have merge buttons when merge possibilities exist");
    }

    [Fact]
    public async Task ChapterList_IndividualChapterButtons_ShouldShowCorrectActionsBasedOnState()
    {
        // Arrange - Test individual chapter row buttons
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        // Set up one merged chapter and one regular chapter
        var mergedChapterInfo = new MergedChapterInfo
        {
            ChapterId = chapters[0].Id,
            MergedChapterNumber = "1",
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 1.1.cbz",
                    PageNames = new List<string> { "page1.jpg" },
                },
            },
            CreatedAt = DateTime.UtcNow,
        };

        _dbContext.MergedChapterInfos.Add(mergedChapterInfo);
        await _dbContext.SaveChangesAsync(CancellationToken.None);

        // Setup revert service - first chapter can be reverted (it's merged)
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subRevertService
            .CanRevertChapterAsync(chapters[0], Arg.Any<CancellationToken>())
            .Returns(true);
        _subRevertService
            .CanRevertChapterAsync(chapters[1], Arg.Any<CancellationToken>())
            .Returns(false);
        _subRevertService
            .CanRevertChapterAsync(chapters[2], Arg.Any<CancellationToken>())
            .Returns(false);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Setup merge coordinator - second chapter can be merged
        var mergeInfo = new MergeActionInfo
        {
            NewMergeGroups = new Dictionary<string, List<Chapter>>
            {
                {
                    "2",
                    new List<Chapter> { chapters[1], chapters[2] }
                },
            },
        };
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(mergeInfo);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Act
        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Assert - Check buttons for merged chapter (should have revert, not merge)
        IElement? chapter1Row = component
            .FindAll("tr")
            .FirstOrDefault(tr => tr.TextContent.Contains("Chapter 1.1.cbz"));

        if (chapter1Row != null)
        {
            IElement? revertButton = chapter1Row
                .QuerySelectorAll("button")
                .FirstOrDefault(b => b.GetAttribute("title")?.Contains("Revert") == true);
            IElement? mergeButton = chapter1Row
                .QuerySelectorAll("button")
                .FirstOrDefault(b => b.GetAttribute("title")?.Contains("Merge") == true);

            Assert.NotNull(revertButton); // Should have revert button
            Assert.Null(mergeButton); // Should NOT have merge button
        }

        // Assert - Check buttons for regular chapters that can be merged
        IElement? chapter2Row = component
            .FindAll("tr")
            .FirstOrDefault(tr => tr.TextContent.Contains("Chapter 1.2.cbz"));

        if (chapter2Row != null)
        {
            IElement? mergeButton = chapter2Row
                .QuerySelectorAll("button")
                .FirstOrDefault(b => b.GetAttribute("title")?.Contains("Merge") == true);
            IElement? revertButton = chapter2Row
                .QuerySelectorAll("button")
                .FirstOrDefault(b => b.GetAttribute("title")?.Contains("Revert") == true);

            Assert.NotNull(mergeButton); // Should have merge button (part of mergeable group)
            Assert.Null(revertButton); // Should NOT have revert button (not merged)
        }
    }

    [Fact]
    public async Task ChapterList_ActualUImerge_ShouldDisplayCorrectMergedChapterElement()
    {
        // Arrange - Test that the correct merged chapter element is displayed after triggering actual UI merge action
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        // Setup chapters so they can be merged (Chapter 1.1 and 1.2)
        chapters[0].FileName = "Chapter 1.1.cbz";
        chapters[0].RelativePath = "Test Manga/Chapter 1.1.cbz";
        chapters[1].FileName = "Chapter 1.2.cbz";
        chapters[1].RelativePath = "Test Manga/Chapter 1.2.cbz";
        await _dbContext.SaveChangesAsync(CancellationToken.None);

        // Setup merge coordinator to indicate these chapters can be merged
        var mergeInfo = new MergeActionInfo
        {
            NewMergeGroups = new Dictionary<string, List<Chapter>>
            {
                {
                    "1",
                    new List<Chapter> { chapters[0], chapters[1] }
                },
            },
        };

#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(mergeInfo);
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Setup merge coordinator to actually perform the merge
        var mergeResult = new List<MergeInfo>
        {
            new(
                new FoundChapter(
                    "Chapter 1.cbz",
                    "Test Manga/Chapter 1.cbz",
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Test Manga", "Chapter 1", "1")
                ),
                new List<OriginalChapterPart>
                {
                    new()
                    {
                        FileName = "Chapter 1.1.cbz",
                        PageNames = new List<string> { "page1.jpg" },
                    },
                    new()
                    {
                        FileName = "Chapter 1.2.cbz",
                        PageNames = new List<string> { "page2.jpg" },
                    },
                },
                "1"
            ),
        };

        _subMergeCoordinator
            .MergeSelectedChaptersAsync(
                Arg.Is<List<Chapter>>(list =>
                    list.Count == 2
                    && list.Any(c => c.Id == chapters[0].Id)
                    && list.Any(c => c.Id == chapters[1].Id)
                ),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                // Simulate the actual merge operation by updating the database
                // Update first chapter to be the merged chapter
                chapters[0].FileName = "Chapter 1.cbz";
                chapters[0].RelativePath = "Test Manga/Chapter 1.cbz";
                _dbContext.Update(chapters[0]); // Ensure EF Core tracks the change

                // Remove the second chapter from database (it was merged into the first)
                _dbContext.Chapters.Remove(chapters[1]);

                // Add merged chapter info to database
                var mergedChapterInfo = new MergedChapterInfo
                {
                    ChapterId = chapters[0].Id,
                    MergedChapterNumber = "1",
                    OriginalParts = mergeResult[0].OriginalParts,
                    CreatedAt = DateTime.UtcNow,
                };
                _dbContext.MergedChapterInfos.Add(mergedChapterInfo);
                _dbContext.SaveChanges();

                return Task.FromResult(mergeResult);
            });

        // Setup revert service to reflect initial and post-merge states
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subRevertService
            .CanRevertChapterAsync(
                Arg.Is<Chapter>(c => c.Id == chapters[0].Id),
                Arg.Any<CancellationToken>()
            )
            .Returns(false, true); // Initially not merged, then after merge, it can be reverted
        _subRevertService
            .CanRevertChapterAsync(
                Arg.Is<Chapter>(c => c.Id == chapters[1].Id),
                Arg.Any<CancellationToken>()
            )
            .Returns(false); // Chapter 1.2 is never merged (gets removed)
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // Setup dialog service to confirm the merge (simulate user clicking "Yes")
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Is<string>(title => title.Contains("Latest Chapter")),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true)); // User confirms the merge

        // Act - Step 1: Render the component initially
        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Verify initial state - both individual chapters should be visible. The chapters load
        // asynchronously, so wait for them to appear.
        component.WaitForAssertion(() =>
        {
            IEnumerable<IElement> rows = component.FindAll("tr");
            Assert.Contains(rows, row => row.TextContent.Contains("Chapter 1.1.cbz"));
            Assert.Contains(rows, row => row.TextContent.Contains("Chapter 1.2.cbz"));
        });

        // Step 2: Count the merge buttons before merging.
        int initialMergeButtonCount = component
            .FindAll("button")
            .Count(btn => btn.GetAttribute("title")?.Contains("Merge this chapter") == true);
        Assert.True(initialMergeButtonCount > 0, "Should find merge buttons in the component");

        // Act - Step 3: Click the merge button to trigger actual UI merge action. The find and click
        // happen inside InvokeAsync so the element's event handler is still valid at click time (the
        // async chapter load re-renders the tree, which otherwise invalidates the element).
        await component.InvokeAsync(() =>
            component
                .FindAll("button")
                .First(btn => btn.GetAttribute("title")?.Contains("Merge this chapter") == true)
                .Click(new MouseEventArgs())
        );

        // The component should automatically refresh after the merge operation

        // Assert - Verify the final state shows the correct merged chapter
        component.WaitForAssertion(() =>
        {
            IEnumerable<IElement> finalRows = component.FindAll("tr");

            // Wait for the refresh that replaces the parts with the merged chapter. Match on the
            // merged filename, not the series name: every row contains "Test Chapter", so that
            // alone would pass before the merge has been reflected in the UI.
            IElement? mergedChapterRow = finalRows.FirstOrDefault(row =>
                row.TextContent.Contains("Chapter 1.cbz")
            );
            Assert.NotNull(mergedChapterRow); // Merged chapter should be visible
        });

        IEnumerable<IElement> finalRows = component.FindAll("tr");

        // 2. Verify that the original individual parts are no longer displayed
        IEnumerable<IElement> finalChapter11 = finalRows.Where(row =>
            row.TextContent.Contains("Chapter 1.1.cbz")
            && !row.TextContent.Contains("Chapter 1.cbz")
        );
        IEnumerable<IElement> finalChapter12 = finalRows.Where(row =>
            row.TextContent.Contains("Chapter 1.2.cbz")
        );

        Assert.Empty(finalChapter11); // Original Chapter 1.1 should not be displayed anymore
        Assert.Empty(finalChapter12); // Original Chapter 1.2 should not be displayed anymore

        // 3. Verify that the merge operation was actually called
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        await _subMergeCoordinator
            .Received(1)
            .MergeSelectedChaptersAsync(
                Arg.Is<List<Chapter>>(list => list.Count == 2),
                Arg.Any<bool>()
            );
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // 4. Verify that the dialog was shown for latest chapter confirmation
        // Note: When clicking the row button (MergeChapterConfirm), includeLatest is set to true automatically,
        // so the dialog is NOT shown. This assertion is only valid for MergeSelectedChapters (toolbar).

        // 5. Verify that the merged chapter shows the correct merged filename
        IEnumerable<IElement> chapterCells = component.FindAll("td");
        IEnumerable<IElement> mergedFilenameCells = chapterCells.Where(cell =>
            cell.TextContent.Contains("Chapter 1.cbz")
        );
        Assert.True(
            mergedFilenameCells.Any(),
            "Merged chapter should display the correct merged filename"
        );

        // 6. Verify that merge info is properly stored in database
        MergedChapterInfo? mergeInfoInDb = _dbContext.MergedChapterInfos.FirstOrDefault(m =>
            m.ChapterId == chapters[0].Id
        );
        Assert.NotNull(mergeInfoInDb); // Merge info should be saved to database
        Assert.Equal("1", mergeInfoInDb.MergedChapterNumber);
        Assert.Equal(2, mergeInfoInDb.OriginalParts.Count); // Should have 2 original parts

        // 7. Verify that revert service was called to update merge status
#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        await _subRevertService
            .Received()
            .CanRevertChapterAsync(Arg.Any<Chapter>(), Arg.Any<CancellationToken>());
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        // 8. Verify that only merged chapters are displayed (merged chapter + third chapter)
        IEnumerable<IElement> dataRows = finalRows.Where(row =>
            row.QuerySelectorAll("td").Any() && !row.ClassList.Contains("mud-table-head")
        ); // Exclude header row

        // Should have at most 2 chapters after merge (merged chapter + third chapter)
        Assert.True(
            dataRows.Count() <= 2,
            "Should have at most 2 chapters after merge (merged chapter + third chapter)"
        );

        // 9. Verify that the merged chapter now shows a revert button instead of merge button
        IEnumerable<IElement> revertButtons = component
            .FindAll("button")
            .Where(btn =>
                btn.GetAttribute("title")?.Contains("Revert this merged chapter") == true
            );
        Assert.True(revertButtons.Any(), "Merged chapter should now show revert button");

        // 10. Verify that the merged chapter no longer shows a merge button
        IEnumerable<IElement> remainingMergeButtons = component
            .FindAll("button")
            .Where(btn => btn.GetAttribute("title")?.Contains("Merge this chapter") == true);
        // Should have fewer merge buttons now (or none if only the merged chapter and third chapter remain)
        Assert.True(
            remainingMergeButtons.Count() < initialMergeButtonCount,
            "Should have fewer merge buttons after merging chapters"
        );
    }

    [Fact]
    public async Task ChapterList_InlineEditCommit_ShouldShowUpdatedTitleWithoutNavigation()
    {
        // Arrange
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        const string initialTitle = "Test Chapter";
        const string updatedTitle = "Updated Chapter";

        // Initial title is already set up in SetupMocks() to return "Test Chapter".
        _subMetadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Test Series", initialTitle, "1")));

#pragma warning disable xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
#pragma warning restore xUnit1051 // Calls to methods which accept CancellationToken should use TestContext.Current.CancellationToken

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );

        // Verify the initial title is shown in the row template before any editing
        component.WaitForAssertion(() =>
        {
            Assert.True(
                component.FindAll("td").Any(td => td.TextContent.Contains(initialTitle)),
                "Initial title should be visible in the table before editing"
            );
        });

        // Enter inline edit mode by clicking the first data row that shows the initial title.
        // The td check distinguishes data rows (using <td>) from header rows (using <th>).
        IElement? editableRow = component
            .FindAll("tr")
            .FirstOrDefault(tr =>
                tr.QuerySelectorAll("td").Any() && tr.TextContent.Contains(initialTitle)
            );
        Assert.NotNull(editableRow);
        await editableRow.ClickAsync(new MouseEventArgs());

        // Wait for the row editing template to appear (MudInput components render in edit mode)
        component.WaitForAssertion(() =>
            Assert.True(
                component.FindComponents<MudInput<string>>().Count > 0,
                "MudInput fields should appear once the row enters edit mode"
            )
        );

        // Set the chapter title using the first MudInput's ValueChanged EventCallback.
        // This is the reliable bunit approach for setting bound values — it invokes the
        // binding's setter directly without triggering DOM-level events that can be misrouted.
        IRenderedComponent<MudInput<string>> titleInputComponent = component
            .FindComponents<MudInput<string>>()
            .First();
        await component.InvokeAsync(() =>
            titleInputComponent.Instance.ValueChanged.InvokeAsync(updatedTitle)
        );

        // Find the commit button by MudBlazor's default English aria-label "Commit edit".
        // This label is set by MudBlazor's InternalMudLocalizer for LanguageResource.MudTable_CommitRow.
        IElement? commitButton = component
            .FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
        Assert.NotNull(commitButton);
        await commitButton.ClickAsync(new MouseEventArgs());

        // Assert: the updated title must appear in the rendered row template after committing,
        // without any navigation. This is the regression case — without the explicit
        // InvokeAsync(StateHasChanged) call at the end of the fire-and-forget RowEditCommit
        // handler, the UI would revert to showing the old title.
        component.WaitForAssertion(() =>
        {
            Assert.True(
                component.FindAll("td").Any(td => td.TextContent.Contains(updatedTitle)),
                "Updated title should be visible in the row template after committing the inline "
                    + "edit without requiring navigation"
            );
        });
    }

    [Fact]
    public async Task ChapterList_DeleteButton_RoutesToCentralDeletionServiceWithoutRawFileMutation()
    {
        string tempRoot = Directory.CreateTempSubdirectory("chapterlist-delete-ui-").FullName;
        try
        {
            (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
            // Deleting the chapter also removes it from Manga.Chapters, which shares this test's
            // `chapters` list, so remember the id before the click.
            int deletedChapterId = chapters[0].Id;
            string notUpscaledRoot = Path.Combine(tempRoot, "not");
            string upscaledRoot = Path.Combine(tempRoot, "up");
            Directory.CreateDirectory(notUpscaledRoot);
            Directory.CreateDirectory(upscaledRoot);
            library.NotUpscaledLibraryPath = notUpscaledRoot;
            library.UpscaledLibraryPath = upscaledRoot;
            await _dbContext.SaveChangesAsync(CancellationToken.None);
            string originalPath = Path.Combine(notUpscaledRoot, chapters[0].RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllBytesAsync(originalPath, [1, 2, 3], CancellationToken.None);
            _subMergeCoordinator
                .GetPossibleMergeActionsAsync(
                    Arg.Any<List<Chapter>>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(new MergeActionInfo());
            _subDialogService
                .ShowMessageBoxAsync(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                )
                .Returns(Task.FromResult<bool?>(true));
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

            IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
                parameters => parameters.Add(p => p.Manga, manga)
            );
            component.WaitForAssertion(() =>
                Assert.Contains(component.FindAll("tr"), row =>
                    row.TextContent.Contains("Chapter 1.1.cbz")
                )
            );

            await component.InvokeAsync(() =>
                component
                    .FindAll("tr")
                    .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                    .QuerySelectorAll("button")
                    .First(b => b.GetAttribute("title") == "Delete chapter")
                    .Click(new MouseEventArgs())
            );

            component.WaitForAssertion(() =>
                _subChapterDeletion
                    .Received(1)
                    .DeleteChapterAsync(
                        Arg.Is<Chapter>(c => c.Id == deletedChapterId),
                        true,
                        true,
                        Arg.Any<CancellationToken>()
                    )
            );
            Assert.True(
                File.Exists(originalPath),
                "The UI must route deletion through the central service and never delete the archive directly."
            );
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, true);
            }
        }
    }

    [Fact]
    public async Task ChapterList_DeleteUpscaledButton_RoutesToCentralServiceWithoutRawFileMutation()
    {
        string tempRoot = Directory.CreateTempSubdirectory("chapterlist-upscaled-ui-").FullName;
        try
        {
            (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
            string notUpscaledRoot = Path.Combine(tempRoot, "not");
            string upscaledRoot = Path.Combine(tempRoot, "up");
            Directory.CreateDirectory(notUpscaledRoot);
            Directory.CreateDirectory(upscaledRoot);
            library.NotUpscaledLibraryPath = notUpscaledRoot;
            library.UpscaledLibraryPath = upscaledRoot;
            chapters[0].IsUpscaled = true;
            await _dbContext.SaveChangesAsync(CancellationToken.None);
            string upscaledPath = Path.Combine(upscaledRoot, chapters[0].RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            await File.WriteAllBytesAsync(upscaledPath, [4, 5, 6], CancellationToken.None);
            _subMergeCoordinator
                .GetPossibleMergeActionsAsync(
                    Arg.Any<List<Chapter>>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(new MergeActionInfo());
            _subDialogService
                .ShowMessageBoxAsync(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                )
                .Returns(Task.FromResult<bool?>(true));
            _subChapterDeletion
                .DeleteUpscaledFileAsync(Arg.Any<Chapter>(), CancellationToken.None)
                .Returns(call =>
                    Task.FromResult(
                        new UpscaledFileDeletionResult(
                            ((Chapter)call[0]).Id,
                            upscaledPath,
                            ChapterFileDeletionStatus.Deleted,
                            true,
                            null
                        )
                    )
                );

            IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
                parameters => parameters.Add(p => p.Manga, manga)
            );
            component.WaitForAssertion(() =>
                Assert.Contains(component.FindAll("tr"), row =>
                    row.TextContent.Contains("Chapter 1.1.cbz")
                )
            );

            await component.InvokeAsync(() =>
                component
                    .FindAll("tr")
                    .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                    .QuerySelectorAll("button")
                    .First(b => b.GetAttribute("title") == "Delete upscaled")
                    .Click(new MouseEventArgs())
            );

            component.WaitForAssertion(() =>
                _subChapterDeletion
                    .Received(1)
                    .DeleteUpscaledFileAsync(
                        Arg.Is<Chapter>(c => c.Id == chapters[0].Id),
                        Arg.Any<CancellationToken>()
                    )
            );
            Assert.True(
                File.Exists(upscaledPath),
                "The UI must route upscaled deletion through the central service and never delete the archive directly."
            );
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, true);
            }
        }
    }

    [Fact]
    public async Task ChapterList_DeleteUpscaledButton_WhenServiceReportsNoOp_DoesNotShowError()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        // Render the row's delete-upscaled action first, then clear the flag before the click so the
        // service sees a chapter that is no longer marked upscaled and answers with its no-op result.
        chapters[0].IsUpscaled = true;
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
        _subChapterDeletion
            .DeleteUpscaledFileAsync(Arg.Any<Chapter>(), CancellationToken.None)
            .Returns(call =>
                Task.FromResult(
                    new UpscaledFileDeletionResult(
                        ((Chapter)call[0]).Id,
                        null,
                        ChapterFileDeletionStatus.AlreadyAbsent,
                        true,
                        "the chapter is not marked as upscaled"
                    )
                )
            );

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        await component.InvokeAsync(() =>
        {
            IElement deleteUpscaledButton = component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(b => b.GetAttribute("title") == "Delete upscaled");

            // Resolve the stale button before clearing the flag on the dispatcher: a pending
            // re-render of the initial load would otherwise replace it with the upscale button.
            chapters[0].IsUpscaled = false;
            deleteUpscaledButton.Click(new MouseEventArgs());
        });

        component.WaitForAssertion(() =>
            _subChapterDeletion
                .Received(1)
                .DeleteUpscaledFileAsync(
                    Arg.Is<Chapter>(c => c.Id == chapters[0].Id && !c.IsUpscaled),
                    Arg.Any<CancellationToken>()
                )
        );
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task ChapterList_DeleteUpscaledButton_WhenFlagCleared_UpdatesRowWithoutLeavingTrackedChanges()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        chapters[0].IsUpscaled = true;
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
        _subChapterDeletion
            .DeleteUpscaledFileAsync(Arg.Any<Chapter>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                Task.FromResult(
                    new UpscaledFileDeletionResult(
                        ((Chapter)call[0]).Id,
                        "/test/upscaled/Chapter 1.1.cbz",
                        ChapterFileDeletionStatus.Deleted,
                        true,
                        null
                    )
                )
            );

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );
        Assert.Contains(
            component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button"),
            button => button.GetAttribute("title") == "Delete upscaled"
        );

        await component.InvokeAsync(() =>
            component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(button => button.GetAttribute("title") == "Delete upscaled")
                .Click(new MouseEventArgs())
        );

        component.WaitForAssertion(() =>
            _subChapterDeletion
                .Received(1)
                .DeleteUpscaledFileAsync(
                    Arg.Is<Chapter>(c => c.Id == chapters[0].Id),
                    Arg.Any<CancellationToken>()
                )
        );
        // The service saved the clear on its own context; the renderer-owned row is updated and
        // accepted as unchanged so a later SaveChanges cannot write back a stale update.
        Assert.False(chapters[0].IsUpscaled);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(chapters[0]).State);
        Assert.False(_dbContext.Entry(chapters[0]).Property(c => c.IsUpscaled).IsModified);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
        component.WaitForAssertion(() =>
            Assert.DoesNotContain(
                component
                    .FindAll("tr")
                    .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                    .QuerySelectorAll("button"),
                button => button.GetAttribute("title") == "Delete upscaled"
            )
        );
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task ChapterList_DeleteUpscaledButton_WhenNonUpscaledAndPathUnset_IsSilentNoOp()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        chapters[0].IsUpscaled = true;
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        await component.InvokeAsync(() =>
        {
            IElement deleteUpscaledButton = component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(b => b.GetAttribute("title") == "Delete upscaled");

            // A stale delete-upscaled button can target a chapter that is no longer marked
            // upscaled, and the library may have no upscaled root configured at all.
            chapters[0].IsUpscaled = false;
            library.UpscaledLibraryPath = null;
            deleteUpscaledButton.Click(new MouseEventArgs());
        });

        await _subChapterDeletion
            .DidNotReceive()
            .DeleteUpscaledFileAsync(Arg.Any<Chapter>(), Arg.Any<CancellationToken>());
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task ChapterList_DeleteUpscaled_WhenServiceThrows_ReportsLocalizedExceptionError()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        chapters[0].IsUpscaled = true;
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
        _subChapterDeletion
            .DeleteUpscaledFileAsync(Arg.Any<Chapter>(), CancellationToken.None)
            .Returns<Task<UpscaledFileDeletionResult>>(_ =>
                Task.FromException<UpscaledFileDeletionResult>(
                    new InvalidOperationException("disk offline")
                )
            );

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        await component.InvokeAsync(() =>
            component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(b => b.GetAttribute("title") == "Delete upscaled")
                .Click(new MouseEventArgs())
        );

        component.WaitForAssertion(() =>
            _subSnackbar
                .Received(1)
                .Add(
                    "Error: the upscaled file of chapter 1 was not deleted (deletion failed): disk offline",
                    Severity.Error
                )
        );
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Success, Arg.Any<Action<SnackbarOptions>?>());
        Assert.Contains(_chapterListLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message == "Failed to delete upscaled file of Chapter 1"
        );
    }

    [Fact]
    public async Task ChapterList_DeleteSelectedUpscaled_SkipsNonUpscaledChaptersInMixedSelection()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        chapters[0].IsUpscaled = true;
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
        _subChapterDeletion
            .DeleteUpscaledFileAsync(Arg.Any<Chapter>(), CancellationToken.None)
            .Returns(call =>
                Task.FromResult(
                    new UpscaledFileDeletionResult(
                        ((Chapter)call[0]).Id,
                        "/test/upscaled/Chapter 1.1.cbz",
                        ChapterFileDeletionStatus.Deleted,
                        true,
                        null
                    )
                )
            );

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        // MudTable renders one row-selection checkbox per chapter in row order.
        IReadOnlyList<IRenderedComponent<MudCheckBox<bool>>> checkboxes = component.FindComponents<
            MudCheckBox<bool>
        >();
        Assert.Equal(3, checkboxes.Count);
        await component.InvokeAsync(async () =>
        {
            await checkboxes[0].Instance.ValueChanged.InvokeAsync(true);
            await checkboxes[1].Instance.ValueChanged.InvokeAsync(true);
        });
        component.WaitForAssertion(() =>
            Assert.False(
                component
                    .FindAll("button")
                    .First(b => b.TextContent.Contains("Delete Upscaled Selected"))
                    .HasAttribute("disabled")
            )
        );

        await component.InvokeAsync(() =>
            component
                .FindAll("button")
                .First(b => b.TextContent.Contains("Delete Upscaled Selected"))
                .Click(new MouseEventArgs())
        );

        component.WaitForAssertion(() =>
            _subChapterDeletion
                .Received(1)
                .DeleteUpscaledFileAsync(
                    Arg.Is<Chapter>(c => c.Id == chapters[0].Id),
                    Arg.Any<CancellationToken>()
                )
        );
        await _subChapterDeletion
            .DidNotReceive()
            .DeleteUpscaledFileAsync(
                Arg.Is<Chapter>(c => c.Id == chapters[1].Id),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task ChapterList_DeleteChapter_WhenNormalFilePreserved_ReportsDetailedLocalizedError()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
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
                        new[]
                        {
                            new ChapterFileDeletionResult(
                                ChapterDeletionFileKind.Normal,
                                "/test/library/Chapter 1.1.cbz",
                                ChapterFileDeletionStatus.PreservedRefused,
                                "the original archive could not be verified"
                            ),
                        }
                    )
                )
            );

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        await component.InvokeAsync(() =>
            component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(b => b.GetAttribute("title") == "Delete chapter")
                .Click(new MouseEventArgs())
        );

        component.WaitForAssertion(() =>
            _subSnackbar
                .Received(1)
                .Add(
                    "Error: the original file of chapter 1 was not deleted (preserved because deletion was refused): the original archive could not be verified",
                    Severity.Error
                )
        );
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Success, Arg.Any<Action<SnackbarOptions>?>());
        Assert.Contains(_chapterListLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message
                == "Failed to delete original file /test/library/Chapter 1.1.cbz for chapter 1 (preserved because deletion was refused): the original archive could not be verified"
        );
        component.WaitForAssertion(() =>
            Assert.DoesNotContain(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );
    }

    [Fact]
    public async Task ChapterList_DeleteChapter_WhenRowRemoved_ReconcilesRendererGraphAndDetachesRow()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        Chapter deletedChapter = chapters[0];
        Assert.Contains(deletedChapter, manga.Chapters);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(deletedChapter).State);
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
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

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        // Select the row that will be deleted so the selection reconciliation is observable.
        IReadOnlyList<IRenderedComponent<MudCheckBox<bool>>> checkboxes = component.FindComponents<
            MudCheckBox<bool>
        >();
        Assert.Equal(3, checkboxes.Count);
        await component.InvokeAsync(async () =>
            await checkboxes[0].Instance.ValueChanged.InvokeAsync(true)
        );
        component.WaitForAssertion(() =>
            Assert.False(
                component
                    .FindAll("button")
                    .First(b => b.TextContent.Contains("Delete Selected"))
                    .HasAttribute("disabled")
            )
        );

        await component.InvokeAsync(() =>
            component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(b => b.GetAttribute("title") == "Delete chapter")
                .Click(new MouseEventArgs())
        );

        // The deletion service removes the row on its own context, so the renderer-owned graph
        // must drop its reference to the chapter (both the navigation collection and the tracked
        // entry) rather than only removing the row from the table. Detaching before mutating the
        // collection keeps EF from zeroing the deleted chapter's FK and nulling its navigation.
        component.WaitForAssertion(() =>
        {
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.2.cbz")
            );
            Assert.DoesNotContain(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            );
            Assert.DoesNotContain(deletedChapter, manga.Chapters);
            Assert.Equal(EntityState.Detached, _dbContext.Entry(deletedChapter).State);
            Assert.Same(manga, deletedChapter.Manga);
            Assert.Equal(manga.Id, deletedChapter.MangaId);
            Assert.False(_dbContext.ChangeTracker.HasChanges());
            // The deleted row was the only selection, so the selection-driven actions must now
            // be disabled instead of acting on a detached, deleted chapter.
            Assert.True(
                component
                    .FindAll("button")
                    .First(b => b.TextContent.Contains("Delete Selected"))
                    .HasAttribute("disabled")
            );
            Assert.True(
                component
                    .FindAll("button")
                    .First(b => b.TextContent.Contains("Upscale Selected"))
                    .HasAttribute("disabled")
            );
        });
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task ChapterList_DeleteChapter_WhenUpscaledFileFailed_ReportsDetailedLocalizedError()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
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
                        new[]
                        {
                            new ChapterFileDeletionResult(
                                ChapterDeletionFileKind.Upscaled,
                                "/test/upscaled/Chapter 1.1.cbz",
                                ChapterFileDeletionStatus.Failed,
                                "disk full"
                            ),
                        }
                    )
                )
            );

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        await component.InvokeAsync(() =>
            component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(b => b.GetAttribute("title") == "Delete chapter")
                .Click(new MouseEventArgs())
        );

        component.WaitForAssertion(() =>
            _subSnackbar
                .Received(1)
                .Add(
                    "Error: the upscaled file of chapter 1 was not deleted (deletion failed): disk full",
                    Severity.Error
                )
        );
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Success, Arg.Any<Action<SnackbarOptions>?>());
        Assert.Contains(_chapterListLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message
                == "Failed to delete upscaled file /test/upscaled/Chapter 1.1.cbz for chapter 1 (deletion failed): disk full"
        );
    }

    [Fact]
    public async Task ChapterList_DeleteChapter_WhenRowRemovalFails_ReportsLocalizedErrorAndKeepsRow()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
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
                        false,
                        Array.Empty<ChapterFileDeletionResult>(),
                        "database save failed"
                    )
                )
            );

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        await component.InvokeAsync(() =>
            component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(b => b.GetAttribute("title") == "Delete chapter")
                .Click(new MouseEventArgs())
        );

        component.WaitForAssertion(() =>
            _subSnackbar
                .Received(1)
                .Add("Error: failed to delete chapter 1: database save failed", Severity.Error)
        );
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Success, Arg.Any<Action<SnackbarOptions>?>());
        Assert.Contains(_chapterListLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message == "Failed to delete chapter 1: database save failed"
        );
        Assert.Contains(component.FindAll("tr"), row =>
            row.TextContent.Contains("Chapter 1.1.cbz")
        );
        Assert.Contains(chapters[0], manga.Chapters);
        Assert.NotEqual(EntityState.Detached, _dbContext.Entry(chapters[0]).State);
    }

    [Fact]
    public async Task ChapterList_DeleteChapter_WhenServiceThrows_ReportsLocalizedExceptionError()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
        _subChapterDeletion
            .DeleteChapterAsync(
                Arg.Any<Chapter>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<ChapterDeletionResult>>(_ =>
                Task.FromException<ChapterDeletionResult>(
                    new InvalidOperationException("disk offline")
                )
            );

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        await component.InvokeAsync(() =>
            component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(b => b.GetAttribute("title") == "Delete chapter")
                .Click(new MouseEventArgs())
        );

        component.WaitForAssertion(() =>
            _subSnackbar
                .Received(1)
                .Add("Error: failed to delete chapter 1: disk offline", Severity.Error)
        );
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Success, Arg.Any<Action<SnackbarOptions>?>());
        Assert.Contains(_chapterListLogger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message == "Failed to delete chapter 1"
        );
        Assert.Contains(component.FindAll("tr"), row =>
            row.TextContent.Contains("Chapter 1.1.cbz")
        );
    }

    [Fact]
    public async Task ChapterList_DeleteUpscaled_WhenFilePreservedForRecovery_ReportsDetailedLocalizedError()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        chapters[0].IsUpscaled = true;
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(true));
        _subChapterDeletion
            .DeleteUpscaledFileAsync(Arg.Any<Chapter>(), CancellationToken.None)
            .Returns(call =>
                Task.FromResult(
                    new UpscaledFileDeletionResult(
                        ((Chapter)call[0]).Id,
                        "/test/upscaled/Chapter 1.1.cbz",
                        ChapterFileDeletionStatus.PreservedForRecovery,
                        false,
                        "the upscaled archive aliases another chapter's original"
                    )
                )
            );

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        await component.InvokeAsync(() =>
            component
                .FindAll("tr")
                .First(tr => tr.TextContent.Contains("Chapter 1.1.cbz"))
                .QuerySelectorAll("button")
                .First(b => b.GetAttribute("title") == "Delete upscaled")
                .Click(new MouseEventArgs())
        );

        component.WaitForAssertion(() =>
            _subSnackbar
                .Received(1)
                .Add(
                    "Error: the upscaled file of chapter 1 was not deleted (preserved for recovery): the upscaled archive aliases another chapter's original",
                    Severity.Error
                )
        );
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Success, Arg.Any<Action<SnackbarOptions>?>());
        Assert.Contains(_chapterListLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message
                == "Failed to delete upscaled file /test/upscaled/Chapter 1.1.cbz for chapter 1 (preserved for recovery): the upscaled archive aliases another chapter's original"
        );
    }

    [Fact]
    public async Task ChapterList_InlineFileNameEdit_RoutesToCentralRenameServiceWithoutRawMove()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        const string initialTitle = "Test Chapter";
        _subMetadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Test Series", initialTitle, "1")));
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());
        _subMangaMetadataChanger
            .RenameChapterFileAsync(
                Arg.Any<Chapter>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new ChapterRenameResult(ChapterRenameStatus.Succeeded)));

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(() =>
            Assert.Contains(component.FindAll("tr"), row =>
                row.QuerySelectorAll("td").Any() && row.TextContent.Contains("Chapter 1.1.cbz")
            )
        );

        IElement editableRow = component
            .FindAll("tr")
            .First(tr =>
                tr.QuerySelectorAll("td").Any() && tr.TextContent.Contains("Chapter 1.1.cbz")
            );
        await component.InvokeAsync(() => editableRow.ClickAsync(new MouseEventArgs()));
        component.WaitForAssertion(() =>
            Assert.True(component.FindComponents<MudInput<string>>().Count >= 2)
        );

        IReadOnlyList<IRenderedComponent<MudInput<string>>> inputs = component.FindComponents<
            MudInput<string>
        >();
        await component.InvokeAsync(() =>
            inputs[1].Instance.ValueChanged.InvokeAsync("Renamed Chapter")
        );
        IElement? commitButton = component
            .FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
        Assert.NotNull(commitButton);
        await component.InvokeAsync(() => commitButton.Click(new MouseEventArgs()));

        component.WaitForAssertion(() =>
            _subMangaMetadataChanger
                .Received(1)
                .RenameChapterFileAsync(
                    Arg.Is<Chapter>(c => c.Id == chapters[0].Id),
                    "Renamed Chapter.cbz",
                    Arg.Any<CancellationToken>()
                )
        );
        _subFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        _subFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>());
    }

    [Fact]
    public async Task ChapterList_InlineRename_ShowsBusyAndCancelWhileChangerBlocked()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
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

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        CancellationToken capturedToken = default;
        _subMangaMetadataChanger
            .ChangeChapterTitle(Arg.Any<Chapter>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedToken = call.ArgAt<CancellationToken>(2);
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        await BeginInlineTitleEditCommitAsync(component, "Renamed Chapter");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains("Renaming Chapter 1.1.cbz...", component.Markup);
                Assert.NotEmpty(component.FindComponents<MudProgressLinear>());
                Assert.Contains(component.FindAll("button"), b => b.TextContent.Contains("Cancel"));
                Assert.False(capturedToken.IsCancellationRequested);
            },
            TimeSpan.FromSeconds(10)
        );

        release.TrySetResult(true);

        component.WaitForAssertion(
            () =>
            {
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                Assert.DoesNotContain(component.FindAll("button"), b =>
                    b.TextContent.Contains("Cancel")
                );
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Renamed Chapter")
                );
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task ChapterList_InlineRename_CancelCancelsTokenAndShowsWarningNotError()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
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

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        CancellationToken capturedToken = default;
        _subMangaMetadataChanger
            .ChangeChapterTitle(Arg.Any<Chapter>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                capturedToken = call.ArgAt<CancellationToken>(2);
                started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, capturedToken);
            });

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        await BeginInlineTitleEditCommitAsync(component, "Renamed Chapter");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("button"), b => b.TextContent.Contains("Cancel")),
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
                Assert.DoesNotContain(component.FindAll("button"), b =>
                    b.TextContent.Contains("Cancel")
                );
                _subSnackbar.Received(1).Add("Chapter rename cancelled.", Severity.Warning);
            },
            TimeSpan.FromSeconds(10)
        );

        // The persisted metadata is unchanged, so refreshing from disk must restore the editor
        // fields to the old values rather than leaving the cancelled edit ("Renamed Chapter") or
        // claiming a rollback that never read the source.
        IReadOnlyList<IRenderedComponent<MudInput<string>>> inputs = await EnterInlineEditAsync(
            component
        );
        Assert.Equal("Test Chapter", GetMudInputValue(inputs[0]));
        Assert.Equal("Chapter 1.1", GetMudInputValue(inputs[1]));
        await _subMetadataHandler
            .Received(2)
            .GetSeriesAndTitleFromComicInfoAsync(
                Arg.Is<string>(path => path.EndsWith("Chapter 1.1.cbz"))
            );
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task ChapterList_InlineRename_CancelAfterPersistedMetadataChangeShowsPersistedTitle()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        bool persistedMetadataCommitted = false;
        _subMetadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ =>
                Task.FromResult(
                    new ExtractedMetadata(
                        "Test Series",
                        persistedMetadataCommitted ? "Persisted Chapter Title" : "Test Chapter",
                        "1"
                    )
                )
            );
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _subMangaMetadataChanger
            .ChangeChapterTitle(Arg.Any<Chapter>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                CancellationToken token = call.ArgAt<CancellationToken>(2);
                started.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                    // Simulate the changer having already written the original archive metadata
                    // before cancellation.
                    persistedMetadataCommitted = true;
                    throw;
                }
            });

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        await BeginInlineTitleEditCommitAsync(component, "Renamed Chapter");

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("button"), b => b.TextContent.Contains("Cancel")),
            TimeSpan.FromSeconds(10)
        );

        IElement cancelButton = component
            .FindAll("button")
            .First(b => b.TextContent.Contains("Cancel"));
        await component.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        component.WaitForAssertion(
            () =>
            {
                IElement row = component
                    .FindAll("tr")
                    .First(tr =>
                        tr.QuerySelectorAll("td").Any()
                        && tr.TextContent.Contains("Chapter 1.1.cbz")
                    );
                Assert.Contains("Persisted Chapter Title", row.TextContent);
                Assert.DoesNotContain("Test Chapter", row.TextContent);
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                _subSnackbar.Received(1).Add("Chapter rename cancelled.", Severity.Warning);
            },
            TimeSpan.FromSeconds(10)
        );

        IReadOnlyList<IRenderedComponent<MudInput<string>>> inputs = await EnterInlineEditAsync(
            component
        );
        Assert.Equal("Persisted Chapter Title", GetMudInputValue(inputs[0]));
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task ChapterList_InlineFileNameRename_CancelCancelsTokenAndRestoresPersistedFields()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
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

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        CancellationToken capturedToken = default;
        string? capturedFileName = null;
        _subMangaMetadataChanger
            .RenameChapterFileAsync(
                Arg.Any<Chapter>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async call =>
            {
                capturedFileName = call.ArgAt<string>(1);
                capturedToken = call.ArgAt<CancellationToken>(2);
                started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, capturedToken);
                return new ChapterRenameResult(ChapterRenameStatus.Succeeded);
            });

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        IReadOnlyList<IRenderedComponent<MudInput<string>>> editInputs = await EnterInlineEditAsync(
            component
        );
        await component.InvokeAsync(() =>
            editInputs[1].Instance.ValueChanged.InvokeAsync("Renamed File")
        );
        await CommitInlineEditAsync(component);

        // Wait on the TCS itself: WaitForAssertion only re-checks on component renders, and the
        // fake blocks after setting started without rendering again.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(started.Task.IsCompletedSuccessfully);
        component.WaitForAssertion(
            () =>
            {
                Assert.Equal("Renamed File.cbz", capturedFileName);
                Assert.False(capturedToken.IsCancellationRequested);
                Assert.Contains("Renaming file Renamed File.cbz...", component.Markup);
                Assert.NotEmpty(component.FindComponents<MudProgressLinear>());
                Assert.Contains(component.FindAll("button"), b => b.TextContent.Contains("Cancel"));
            },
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
                Assert.DoesNotContain(component.FindAll("button"), b =>
                    b.TextContent.Contains("Cancel")
                );
                _subSnackbar.Received(1).Add("Chapter rename cancelled.", Severity.Warning);
            },
            TimeSpan.FromSeconds(10)
        );

        IReadOnlyList<IRenderedComponent<MudInput<string>>> inputs = await EnterInlineEditAsync(
            component
        );
        Assert.Equal("Test Chapter", GetMudInputValue(inputs[0]));
        Assert.Equal("Chapter 1.1", GetMudInputValue(inputs[1]));
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task ChapterList_InlineRename_CancelBeforeStart_NeverInvokesChanger()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();

        // Park the post-cancel persisted-state refresh so the cancelling UI state (progress bar
        // still up, Cancel button disabled) stays observable before the flow unwinds.
        var cancelRefreshGate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int persistedRefreshCalls = 0;
        _subMetadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(async call =>
            {
                string path = call.Arg<string>();
                if (
                    path.EndsWith("Chapter 1.1.cbz", StringComparison.Ordinal)
                    && Interlocked.Increment(ref persistedRefreshCalls) >= 2
                )
                {
                    await cancelRefreshGate.Task;
                }

                return new ExtractedMetadata("Test Series", "Test Chapter", "1");
            });
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters => parameters.Add(p => p.Manga, manga)
        );
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("tr"), row =>
                    row.TextContent.Contains("Chapter 1.1.cbz")
                ),
            TimeSpan.FromSeconds(10)
        );

        // Land the cancel deterministically in the window between the busy state rendering and
        // the metadata changer running: the hook fires on the renderer's sync context right after
        // the busy render and before the token check.
        bool cancelWindowHookInvoked = false;
        component.Instance.AfterChapterRenameBusyRenderForTests = cancelRename =>
        {
            cancelWindowHookInvoked = true;
            cancelRename();
        };

        await BeginInlineTitleEditCommitAsync(component, "Renamed Chapter");

        // While the post-cancel refresh is parked, the cancelling state must be visible: the
        // progress bar is still up and the Cancel button is disabled.
        component.WaitForAssertion(
            () =>
            {
                Assert.True(cancelWindowHookInvoked);
                Assert.Contains("Cancelling rename...", component.Markup);
                Assert.NotEmpty(component.FindComponents<MudProgressLinear>());
                IElement cancelButton = component
                    .FindAll("button")
                    .First(b => b.TextContent.Contains("Cancel"));
                Assert.True(
                    cancelButton.HasAttribute("disabled")
                        || cancelButton.ClassList.Contains("mud-disabled")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        cancelRefreshGate.TrySetResult(true);

        component.WaitForAssertion(
            () =>
            {
                // The cancel landed before the changer ran, so no rename call may have happened.
                _subMangaMetadataChanger
                    .DidNotReceive()
                    .ChangeChapterTitle(
                        Arg.Any<Chapter>(),
                        Arg.Any<string>(),
                        Arg.Any<CancellationToken>()
                    );
                _subMangaMetadataChanger
                    .DidNotReceive()
                    .RenameChapterFileAsync(
                        Arg.Any<Chapter>(),
                        Arg.Any<string>(),
                        Arg.Any<CancellationToken>()
                    );
                Assert.Empty(component.FindComponents<MudProgressLinear>());
                Assert.DoesNotContain(component.FindAll("button"), b =>
                    b.TextContent.Contains("Cancel")
                );
                _subSnackbar.Received(1).Add("Chapter rename cancelled.", Severity.Warning);
            },
            TimeSpan.FromSeconds(10)
        );

        // The row fields must be restored to the persisted values, not the cancelled edit.
        IReadOnlyList<IRenderedComponent<MudInput<string>>> inputs = await EnterInlineEditAsync(
            component
        );
        Assert.Equal("Test Chapter", GetMudInputValue(inputs[0]));
        Assert.Equal("Chapter 1.1", GetMudInputValue(inputs[1]));
        _subSnackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task ChapterList_DisabledParameter_DisablesRowActionsAndInlineEditing()
    {
        (Manga manga, Library library, List<Chapter> chapters) = await CreateTestDataAsync();
        _subMergeCoordinator
            .GetPossibleMergeActionsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MergeActionInfo());

        IRenderedComponent<ChapterList> component = RenderComponentWithProviders<ChapterList>(
            parameters =>
            {
                parameters.Add(p => p.Manga, manga);
                parameters.Add(p => p.Disabled, true);
            }
        );
        component.WaitForAssertion(
            () => Assert.NotEmpty(component.FindAll("tr")),
            TimeSpan.FromSeconds(10)
        );

        IElement row = GetChapterRow(component);
        IReadOnlyList<IElement> rowButtons = row.QuerySelectorAll("button").ToList();
        Assert.NotEmpty(rowButtons);

        // The rename/merge lock (Disabled) gates mutation and structural actions, but upscale
        // enqueue stays enabled: only UpscaleDisabled (the delete lock) may disable it.
        IElement upscaleButton = rowButtons.First(button =>
            button.GetAttribute("title") == "Upscale"
        );
        Assert.All(rowButtons.Where(button => button != upscaleButton), button =>
            Assert.True(
                button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled"),
                "Non-upscale row action buttons must be disabled while ChapterList.Disabled "
                    + "is true"
            )
        );
        Assert.False(
            upscaleButton.HasAttribute("disabled")
                || upscaleButton.ClassList.Contains("mud-disabled"),
            "The Upscale button must stay enabled under the rename/merge lock; only "
                + "UpscaleDisabled may disable it"
        );

        // The pager's rows-per-page select renders one MudInput; entering row edit mode adds the
        // title and filename editors (two more).
        int inputsBefore = component.FindComponents<MudInput<string>>().Count;
        await component.InvokeAsync(() => row.ClickAsync(new MouseEventArgs()));
        Assert.Equal(inputsBefore, component.FindComponents<MudInput<string>>().Count);
    }

    #region Helper Methods

    private static IElement GetChapterRow(IRenderedComponent<ChapterList> component)
    {
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("tr"), row =>
                    row.QuerySelectorAll("td").Any() && row.TextContent.Contains("Chapter 1.1.cbz")
                ),
            TimeSpan.FromSeconds(10)
        );
        return component
            .FindAll("tr")
            .First(tr =>
                tr.QuerySelectorAll("td").Any() && tr.TextContent.Contains("Chapter 1.1.cbz")
            );
    }

    private static async Task<
        IReadOnlyList<IRenderedComponent<MudInput<string>>>
    > EnterInlineEditAsync(IRenderedComponent<ChapterList> component)
    {
        IElement editableRow = GetChapterRow(component);
        await component.InvokeAsync(() => editableRow.ClickAsync(new MouseEventArgs()));
        component.WaitForAssertion(
            () => Assert.True(component.FindComponents<MudInput<string>>().Count >= 2),
            TimeSpan.FromSeconds(10)
        );
        return component.FindComponents<MudInput<string>>();
    }

    private static async Task CommitInlineEditAsync(IRenderedComponent<ChapterList> component)
    {
        IElement? commitButton = component
            .FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
        Assert.NotNull(commitButton);
        // Fire-and-forget click: the commit handler blocks until the fake changer returns.
        await component.InvokeAsync(() => commitButton!.Click(new MouseEventArgs()));
    }

    private static string GetMudInputValue(IRenderedComponent<MudInput<string>> input)
    {
        IElement element = input.Find("input");
        return element.GetAttribute("value") ?? string.Empty;
    }

    private static async Task BeginInlineTitleEditCommitAsync(
        IRenderedComponent<ChapterList> component,
        string newTitle
    )
    {
        IReadOnlyList<IRenderedComponent<MudInput<string>>> inputs = await EnterInlineEditAsync(
            component
        );
        await component.InvokeAsync(() => inputs[0].Instance.ValueChanged.InvokeAsync(newTitle));
        await CommitInlineEditAsync(component);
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

    private static FoundChapter CreateFoundChapter(string fileName, string chapterNumber)
    {
        return new FoundChapter(
            fileName,
            fileName, // Relative path same as filename for test
            ChapterStorageType.Cbz,
            new ExtractedMetadata(
                "Test Series",
                Path.GetFileNameWithoutExtension(fileName),
                chapterNumber
            )
        );
    }

    private IRenderedComponent<T> RenderComponentWithProviders<T>(
        Action<ComponentParameterCollectionBuilder<T>>? parameterBuilder = null
    )
        where T : class, IComponent
    {
        // In bUnit v2, create a RenderFragment that wraps the component with MudPopoverProvider
        // and forwards parameters using AddComponentParameter
        RenderFragment fragment = builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
        };

        // First render the provider
        Render(fragment);

        // Then render the actual component with parameters
        if (parameterBuilder != null)
        {
            return Render<T>(parameterBuilder);
        }
        else
        {
            return Render<T>();
        }
    }

    #endregion
}
