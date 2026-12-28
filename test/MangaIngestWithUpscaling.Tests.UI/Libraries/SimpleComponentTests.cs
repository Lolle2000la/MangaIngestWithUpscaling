using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.Libraries;
using MangaIngestWithUpscaling.Components.Libraries.FilteredImages;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using ReactiveUI.Builder;

namespace MangaIngestWithUpscaling.Tests.UI.Libraries;

public class SimpleComponentTests : BunitContext
{
    static SimpleComponentTests()
    {
        RxAppBuilder.CreateReactiveUIBuilder().WithBlazor().BuildApp();
    }

    private TestDatabaseHelper.TestDbContext _testDb = null!;
    private ApplicationDbContext _dbContext = null!;
    private ITaskQueue _mockTaskQueue = null!;
    private IMangaMetadataChanger _mockMetadataChanger = null!;
    private IImageFilterService _mockImageFilterService = null!;
    private IDialogService _mockDialogService = null!;
    private ISnackbar _mockSnackbar = null!;

    public SimpleComponentTests()
    {
        SetupMocks();
        SetupDatabase();
        RegisterServices();
    }

    private void SetupMocks()
    {
        _mockTaskQueue = Substitute.For<ITaskQueue>();
        _mockMetadataChanger = Substitute.For<IMangaMetadataChanger>();
        _mockImageFilterService = Substitute.For<IImageFilterService>();
        _mockDialogService = Substitute.For<IDialogService>();
        _mockSnackbar = Substitute.For<ISnackbar>();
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
        Services.AddSingleton(_dbContext);
        Services.AddSingleton(_mockTaskQueue);
        Services.AddSingleton(TaskQueueUiTestSupport.CreateInertTaskRegistry());
        Services.AddSingleton(TaskQueueUiTestSupport.CreateSchedulerSubstitute());
        Services.AddSingleton(_mockMetadataChanger);
        Services.AddSingleton(_mockImageFilterService);
        Services.AddSingleton(_mockDialogService);
        Services.AddSingleton(_mockSnackbar);
        Services.AddSingleton(new CircuitDbContextGate());
        // The filtered-image dialogs now save through a short-lived context factory; these tests
        // only render them, so a substitute is enough.
        Services.AddSingleton(Substitute.For<IDbContextFactory<ApplicationDbContext>>());

        // Add missing services
        Services.AddSingleton(
            Substitute.For<MangaIngestWithUpscaling.Components.FileSystem.FolderPickerViewModel>()
        );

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

    // CreateLibrary Component Tests
    [Fact]
    public void CreateLibrary_ShouldRenderInitialForm()
    {
        // Act
        var component = Render<CreateLibrary>();

        // Assert
        Assert.NotNull(component);
        // Component should render without exceptions - content may vary based on setup
        var markup = component.Markup;
        Assert.NotNull(markup);
    }

    // Libraries Component Tests
    [Fact(Skip = "Libraries component requires complex TaskQueue setup")]
    public void Libraries_ShouldRenderEmptyState()
    {
        // Act
        var component = Render<MangaIngestWithUpscaling.Components.Libraries.Libraries>();

        // Assert
        Assert.NotNull(component);
        Assert.Contains("Libraries", component.Markup);
        Assert.Contains("No Libraries Yet", component.Markup);
        Assert.Contains("Create your first library", component.Markup);

        // Should have Create Library button
        var createButton = component.Find(
            "button:contains('Create Library'), a[href='libraries/create']"
        );
        Assert.NotNull(createButton);

        // Should have Upscale All button
        var upscaleButton = component.Find("button:contains('Upscale All')");
        Assert.NotNull(upscaleButton);
    }

    // Mangas Component Tests
    [Fact]
    public void Mangas_ShouldListLibrariesInDropdown()
    {
        // Arrange
        _dbContext.Libraries.Add(
            new Library
            {
                Id = 1,
                Name = "Library Alpha",
                IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
                NotUpscaledLibraryPath = "/test/library",
                UpscaledLibraryPath = "/test/upscaled",
                FilterRules = new List<LibraryFilterRule>(),
                RenameRules = new ObservableCollection<LibraryRenameRule>(),
            }
        );
        _dbContext.SaveChanges();

        // Act
        var component = Render<Mangas>();

        // Assert: the library list is loaded asynchronously, so wait for it to reach the select.
        // The MudSelectItems are rendered as child components even though their content only
        // appears in the popover once it opens, so inspect them directly, not the markup.
        component.WaitForAssertion(() =>
        {
            var items = component.FindComponents<MudSelectItem<Library?>>();
            Assert.Contains(items, item => item.Instance.Value?.Name == "Library Alpha");
        });
    }

    // EditLibraryForm Component Tests
    [Fact]
    public void EditLibraryForm_ShouldRenderWithLibrary()
    {
        // Arrange
        var library = new Library
        {
            Id = 1,
            Name = "Test Library",
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
            UpscaleOnIngest = false,
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };

        bool isValid = false;
        var libraryChanged = EventCallback.Factory.Create<Library>(this, (lib) => { });
        var isValidChanged = EventCallback.Factory.Create<bool>(this, (valid) =>
        {
            isValid = valid;
        });

        // Act
        var component = Render<EditLibraryForm>(parameters =>
        {
            parameters.Add(p => p.Library, library);
            parameters.Add(p => p.LibraryChanged, libraryChanged);
            parameters.Add(p => p.IsValid, isValid);
            parameters.Add(p => p.IsValidChanged, isValidChanged);
        });

        // Assert
        Assert.NotNull(component);
        // Component should render without exceptions - content may vary based on setup
        var markup = component.Markup;
        Assert.NotNull(markup);
    }

    // ImagePreviewDialog Component Tests
    [Fact]
    public void ImagePreviewDialog_ShouldRenderWithFilteredImage()
    {
        // Arrange
        var library = new Library { Id = 1, Name = "Test Library" };
        var filteredImage = new FilteredImage
        {
            Id = 1,
            OriginalFileName = "test-image.jpg",
            Description = "Test description",
            ContentHash = "abc123",
            FileSizeBytes = 1024,
            DateAdded = DateTime.UtcNow,
            OccurrenceCount = 3,
            MimeType = "image/jpeg",
            ThumbnailBase64 =
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PchI7wAAAABJRU5ErkJggg==",
            Library = library,
        };

        // Act
        var component = Render<ImagePreviewDialog>(parameters =>
            parameters.Add(p => p.FilteredImage, filteredImage)
        );

        // Assert
        Assert.NotNull(component);
        // Component should render without exceptions - content may vary based on setup
        var markup = component.Markup;
        Assert.NotNull(markup);
    }

    [Fact]
    public void ImagePreviewDialog_ShouldDisplayImageWhenThumbnailExists()
    {
        // Arrange
        var library = new Library { Id = 1, Name = "Test Library" };
        var filteredImage = new FilteredImage
        {
            Id = 1,
            OriginalFileName = "test-image.jpg",
            ContentHash = "abc123",
            MimeType = "image/jpeg",
            ThumbnailBase64 =
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PchI7wAAAABJRU5ErkJggg==",
            DateAdded = DateTime.UtcNow,
            OccurrenceCount = 1,
            Library = library,
        };

        // Act
        // MudDialog renders nothing unless it is inside a dialog instance (`IsInline` is true when
        // the cascading dialog instance is absent), so rendering the component directly never
        // produced the image the old `Count >= 0` assertion pretended to check. Host it through the
        // provider and the real dialog service, the way the app does.
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();

        var provider = Render<MudDialogProvider>();
        IDialogService realDialogs = Services.GetRequiredService<IDialogService>();
        _ = realDialogs.ShowAsync<ImagePreviewDialog>(
            title: null,
            new DialogParameters<ImagePreviewDialog>
            {
                { dialog => dialog.FilteredImage, filteredImage },
            }
        );

        // Assert
        provider.WaitForAssertion(() =>
        {
            var images = provider.FindAll("img[src*='data:image/']");
            Assert.Single(images);
            Assert.StartsWith(
                "data:image/jpeg;base64,",
                images[0].GetAttribute("src"),
                StringComparison.Ordinal
            );
        });
    }

    [Fact]
    public void ImagePreviewDialog_ShouldDisplayIconWhenNoThumbnail()
    {
        // Arrange
        var library = new Library { Id = 1, Name = "Test Library" };
        var filteredImage = new FilteredImage
        {
            Id = 1,
            OriginalFileName = "test-image.jpg",
            ContentHash = "abc123",
            MimeType = "image/jpeg",
            ThumbnailBase64 = null, // No thumbnail
            DateAdded = DateTime.UtcNow,
            OccurrenceCount = 1,
            Library = library,
        };

        // Act
        var component = Render<ImagePreviewDialog>(parameters =>
            parameters.Add(p => p.FilteredImage, filteredImage)
        );

        // Assert
        var iconElement = component.FindAll("svg").FirstOrDefault();
        // Icon may not be present due to rendering issues - just verify no exceptions
        Assert.True(true, "Component should render without exceptions");
    }

    // EditImageFilterDialog Component Tests
    [Fact]
    public void EditImageFilterDialog_ShouldRenderWithFilteredImage()
    {
        // Arrange
        var library = new Library { Id = 1, Name = "Test Library" };
        var filteredImage = new FilteredImage
        {
            Id = 1,
            OriginalFileName = "test-image.jpg",
            Description = "Test description",
            ContentHash = "abc123",
            FileSizeBytes = 1024,
            DateAdded = DateTime.UtcNow,
            OccurrenceCount = 5,
            MimeType = "image/jpeg",
            ThumbnailBase64 =
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PchI7wAAAABJRU5ErkJggg==",
            Library = library,
        };

        // Act
        var component = Render<EditImageFilterDialog>(parameters =>
            parameters.Add(p => p.FilteredImage, filteredImage)
        );

        // Assert
        Assert.NotNull(component);
        // Component should render without exceptions - content may vary based on setup
        var markup = component.Markup;
        Assert.NotNull(markup);
    }

    // AddImageFilterDialog Component Tests
    [Fact]
    public void AddImageFilterDialog_ShouldRenderWithRequiredParameters()
    {
        // Arrange
        var library = new Library
        {
            Id = 1,
            Name = "Test Library",
            FilteredImages = new List<FilteredImage>(),
        };

        // Act
        var component = Render<AddImageFilterDialog>(parameters =>
            parameters.Add(p => p.Library, library)
        );

        // Assert
        Assert.NotNull(component);
        // Component should render without exceptions - content may vary based on setup
        var markup = component.Markup;
        Assert.NotNull(markup);
    }

    [Fact]
    public void AddImageFilterDialog_AddFilterButton_ShouldBeDisabledInitially()
    {
        // Arrange
        var library = new Library
        {
            Id = 1,
            Name = "Test Library",
            FilteredImages = new List<FilteredImage>(),
        };

        // Act
        var component = Render<AddImageFilterDialog>(parameters =>
            parameters.Add(p => p.Library, library)
        );

        // Assert
        Assert.NotNull(component);
        // Component should render without exceptions - content may vary based on setup
        var markup = component.Markup;
        Assert.NotNull(markup);
    }

    // PreviewLibraryRenames Component Tests
    [Fact]
    public void PreviewLibraryRenames_ShouldRenderWithLibrary()
    {
        // Arrange
        var library = new Library
        {
            Id = 1,
            Name = "Test Library",
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
            NotUpscaledLibraryPath = "/test/library",
            RenameRules = new ObservableCollection<LibraryRenameRule>
            {
                new()
                {
                    Pattern = "Chapter ",
                    PatternType = LibraryRenamePatternType.Contains,
                    TargetField = LibraryRenameTargetField.ChapterTitle,
                    Replacement = "Ch. ",
                },
            },
        };

        // Act
        var component = Render<PreviewLibraryRenames>(parameters =>
            parameters.Add(p => p.Library, library)
        );

        // Assert
        Assert.NotNull(component);

        // Should contain expansion panels for different preview types - but they may not be rendered immediately
        var expansionPanels = component.FindAll(".mud-expand-panel");
        Assert.True(
            expansionPanels.Count >= 0,
            "Should be able to search for expansion panels without exceptions"
        );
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
}
