using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.Analysis;

public class OnSplitsAppliedAsyncTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _dbContext;
    private readonly UnifiedTaskScheduler _taskScheduler;
    private readonly ServiceProvider _serviceProvider;
    private readonly IChapterChangedNotifier _chapterChangedNotifier;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<SplitProcessingCoordinator> _logger;
    private readonly ISplitProcessingStateManager _stateManager;
    private readonly ILogger<SplitProcessingStateManager> _stateManagerLogger;
    private readonly TestDbContextFactory _factory;
    private readonly SplitProcessingCoordinator _coordinator;

    public OnSplitsAppliedAsyncTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        _factory = _testDb.CreateFactory();
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(_factory);
        services.AddScoped(sp =>
            sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext()
        );
        services.AddTestUnifiedTaskScheduler();
        _serviceProvider = services.BuildServiceProvider();
        _taskScheduler = TestSchedulerFactory.Create(_serviceProvider);
        _chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        _fileSystem = Substitute.For<IFileSystem>();
        _logger = Substitute.For<ILogger<SplitProcessingCoordinator>>();
        _stateManagerLogger = Substitute.For<ILogger<SplitProcessingStateManager>>();
        _stateManager = new SplitProcessingStateManager(_factory, _stateManagerLogger);

        _coordinator = new SplitProcessingCoordinator(
            _factory,
            _chapterChangedNotifier,
            _fileSystem,
            _logger,
            _stateManager,
            _taskScheduler
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        await _testDb.DisposeAsync();
    }

    [Fact]
    public async Task OnSplitsAppliedAsync_WithMangaInheritingFromLibrary_SchedulesUpscaleTask()
    {
        // This test reproduces the bug where manga with no specific preference
        // (inheriting from library) don't get upscale tasks scheduled

        // Arrange
        var profile = new UpscalerProfile
        {
            Name = "Test Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.UpscalerProfiles.Add(profile);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/path",
            UpscaledLibraryPath = "/test/upscaled",
            UpscaleOnIngest = true,
            UpscalerProfileId = profile.Id, // Library has a profile
            UpscalerProfile = profile,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            LibraryId = library.Id,
            Library = library,
            // NO UpscalerProfilePreference - inherits from library
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = "manga/chapter1.cbz",
            MangaId = manga.Id,
            Manga = manga,
            IsUpscaled = false,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await _coordinator.OnSplitsAppliedAsync(
            chapter.Id,
            1,
            TestContext.Current.CancellationToken
        );

        // Assert
        // UpscaleTask should be enqueued because UpscaleOnIngest is true
        // and the manga inherits the profile from the library
        var tasks = await _dbContext.PersistedTasks.ToListAsync(
            TestContext.Current.CancellationToken
        );
        Assert.Contains(tasks, t => t.Data is UpscalePagesTask);
    }

    [Fact]
    public async Task OnSplitsAppliedAsync_WithMangaWithSpecificPreference_SchedulesUpscaleTask()
    {
        // This test verifies that manga with a specific preference also work correctly

        // Arrange
        var libraryProfile = new UpscalerProfile
        {
            Name = "Library Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.UpscalerProfiles.Add(libraryProfile);

        var mangaProfile = new UpscalerProfile
        {
            Name = "Manga Profile",
            ScalingFactor = ScaleFactor.FourX,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 85,
        };
        _dbContext.UpscalerProfiles.Add(mangaProfile);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/path",
            UpscaledLibraryPath = "/test/upscaled",
            UpscaleOnIngest = true,
            UpscalerProfileId = libraryProfile.Id,
            UpscalerProfile = libraryProfile,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreferenceId = mangaProfile.Id,
            UpscalerProfilePreference = mangaProfile, // Has specific preference
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = "manga/chapter1.cbz",
            MangaId = manga.Id,
            Manga = manga,
            IsUpscaled = false,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await _coordinator.OnSplitsAppliedAsync(
            chapter.Id,
            1,
            TestContext.Current.CancellationToken
        );

        // Assert
        // UpscaleTask should be enqueued with the manga's specific profile
        var tasks = await _dbContext.PersistedTasks.ToListAsync(
            TestContext.Current.CancellationToken
        );
        Assert.Contains(tasks, t => t.Data is UpscalePagesTask);
    }

    [Fact]
    public async Task OnSplitsAppliedAsync_UsesFreshFactoryContext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Name = "No upscale library" };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(ct);
        var manga = new Manga { PrimaryTitle = "Manga", Library = library };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);
        var chapter = new Chapter { FileName = "ch1.cbz", Manga = manga };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);
        int before = _factory.CreatedCount;

        await _coordinator.OnSplitsAppliedAsync(chapter.Id, 1, ct);

        Assert.True(_factory.CreatedCount > before);
    }
}
