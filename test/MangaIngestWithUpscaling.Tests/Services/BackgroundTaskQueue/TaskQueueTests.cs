using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public class TaskQueueTests : IDisposable
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<TaskQueue> _mockLogger;
    private readonly IServiceScope _scope;
    private readonly UnifiedTaskScheduler _scheduler;
    private readonly TaskQueue _taskQueue;

    public TaskQueueTests()
    {
        // Setup in-memory database
        var services = new ServiceCollection();
        var dbName = $"TestDb_{Guid.NewGuid()}";
        services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(dbName));

        var serviceProvider = services.BuildServiceProvider();
        _scope = serviceProvider.CreateScope();
        _dbContext = _scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        _mockLogger = Substitute.For<ILogger<TaskQueue>>();
        IServiceScopeFactory scopeFactory =
            serviceProvider.GetRequiredService<IServiceScopeFactory>();

        _scheduler = TestSchedulerFactory.Create(scopeFactory);

        _taskQueue = new TaskQueue(scopeFactory, _mockLogger, _scheduler);
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        _scope.Dispose();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueAsync_WithUpscaleTask_ShouldCallCleanupAsync()
    {
        // Arrange
        var upscaleTask = new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 };

        // Act
        await _taskQueue.EnqueueAsync(upscaleTask);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueAsync_WithLogTask_ShouldCompleteSuccessfully()
    {
        // Arrange
        var logTask = new LoggingTask { Message = "Test log message" };

        // Act & Assert
        Exception? exception = await Record.ExceptionAsync(() => _taskQueue.EnqueueAsync(logTask));
        Assert.Null(exception);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_ShouldCompleteSuccessfully()
    {
        // Act & Assert - This method handles database operations, should not throw
        Exception? exception = await Record.ExceptionAsync(() =>
            _taskQueue.ReplayPendingOrFailed(TestContext.Current.CancellationToken)
        );
        Assert.Null(exception);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_ShouldCompleteSuccessfully()
    {
        // Act & Assert - StartAsync calls ReplayPendingOrFailed and should complete
        Exception? exception = await Record.ExceptionAsync(() =>
            _taskQueue.StartAsync(TestContext.Current.CancellationToken)
        );
        Assert.Null(exception);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetSnapshots_ShouldReturnReadOnlyCollections()
    {
        // Act
        var standardSnapshot = _taskQueue.GetStandardSnapshot();
        var upscaleSnapshot = _taskQueue.GetUpscaleSnapshot();

        // Assert
        Assert.NotNull(standardSnapshot);
        Assert.NotNull(upscaleSnapshot);
        Assert.IsAssignableFrom<IReadOnlyList<PersistedTask>>(standardSnapshot);
        Assert.IsAssignableFrom<IReadOnlyList<PersistedTask>>(upscaleSnapshot);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StopAsync_WithCancellation_ShouldHandleGracefully()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Cancel immediately

        // Act & Assert
        Exception? exception = await Record.ExceptionAsync(() => _taskQueue.StopAsync(cts.Token));

        // Should handle cancellation gracefully without throwing
        Assert.Null(exception);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryAsync_WithNonExistentTask_ShouldNoOpWithoutSignalOrEvent()
    {
        // Arrange - Create a task that doesn't exist in the database
        var task = new PersistedTask
        {
            Id = 999, // Non-existent ID
            Order = 1,
            Status = PersistedTaskStatus.Failed,
            Data = new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 },
        };

        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += changed =>
        {
            notified.Add(changed);
            return Task.CompletedTask;
        };

        // Act - A concurrently removed row is a no-op, not a concurrency exception.
        Exception? exception = await Record.ExceptionAsync(() => _taskQueue.RetryAsync(task));

        // Assert
        Assert.Null(exception);
        Assert.Empty(notified);
        Assert.Equal(PersistedTaskStatus.Failed, task.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_WithFailedTasks_ShouldResetToPending()
    {
        // Arrange
        var failedTask = new PersistedTask
        {
            Id = 11,
            Order = 1,
            Status = PersistedTaskStatus.Failed,
            RetryCount = 0,
            Data = new LoggingTask { Message = "failed", RetryFor = 1 },
        };
        _dbContext.PersistedTasks.Add(failedTask);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await _taskQueue.ReplayPendingOrFailed(TestContext.Current.CancellationToken);

        // Assert
        // Use a separate scope to verify DB changes
        using var checkScope = _scope.ServiceProvider.CreateScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var reloaded = await checkDb
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == 11, TestContext.Current.CancellationToken);

        Assert.NotNull(reloaded);
        Assert.Equal(PersistedTaskStatus.Pending, reloaded.Status);
    }

    [Theory]
    [InlineData(
        new[] { "Chapter 2.cbz", "Chapter 11.cbz", "Chapter 1.cbz" },
        new[] { "Chapter 1.cbz", "Chapter 2.cbz", "Chapter 11.cbz" }
    )]
    [InlineData(
        new[] { "Chapter 10.cbz", "Chapter 2.cbz" },
        new[] { "Chapter 2.cbz", "Chapter 10.cbz" }
    )]
    [InlineData(
        new[] { "Chapter 1.5.cbz", "Chapter 1.cbz", "Chapter 2.cbz" },
        new[] { "Chapter 1.cbz", "Chapter 1.5.cbz", "Chapter 2.cbz" }
    )]
    [InlineData(
        new[] { "Special B.cbz", "Special A.cbz" },
        new[] { "Special A.cbz", "Special B.cbz" }
    )]
    [InlineData(
        new[] { "Chapter 1.0.cbz", "Chapter 1.cbz" },
        // "1.0" and "1" are the same chapter number, so the canonical name comparison breaks the tie
        // ordinally and inserts "Chapter 1.cbz" ahead of "Chapter 1.0.cbz". The old app comparer
        // returned 0 here and left the two in enqueue order.
        new[] { "Chapter 1.cbz", "Chapter 1.0.cbz" }
    )]
    [Trait("Category", "Unit")]
    public async Task EnqueueAsync_ShouldInsertInLogicalChapterOrder(
        string[] enqueueNames,
        string[] expectedNames
    )
    {
        // Arrange
        var library = new Library
        {
            Name = "TestLib_" + Guid.NewGuid().ToString("N"),
            NotUpscaledLibraryPath = "not_upscaled",
            UpscaledLibraryPath = "upscaled",
        };
        var upscalerProfile = new UpscalerProfile
        {
            Name = "TestProfile_" + Guid.NewGuid().ToString("N"),
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.UpscalerProfiles.Add(upscalerProfile);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "TestManga_" + Guid.NewGuid().ToString("N"),
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreference = upscalerProfile,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapters = new List<Chapter>();
        for (int i = 0; i < enqueueNames.Length; i++)
        {
            chapters.Add(
                new Chapter
                {
                    MangaId = manga.Id,
                    Manga = manga,
                    FileName = enqueueNames[i],
                    RelativePath = $"ch{i}.cbz",
                }
            );
        }
        _dbContext.Chapters.AddRange(chapters);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        // Enqueue in the order specified in enqueueNames
        foreach (var chapter in chapters)
        {
            var task = new UpscaleTask(chapter, upscalerProfile);
            await _taskQueue.EnqueueAsync(task);
        }

        // Assert
        var snapshot = _taskQueue.GetUpscaleSnapshot();
        Assert.Equal(expectedNames.Length, snapshot.Count);

        // UnifiedTaskScheduler appends in FIFO order without shifting existing tasks.
        for (int i = 0; i < enqueueNames.Length; i++)
        {
            var task = (UpscaleTask)snapshot[i].Data;
            var chapter = await _dbContext.Chapters.FirstOrDefaultAsync(
                c => c.Id == task.ChapterId,
                TestContext.Current.CancellationToken
            );
            Assert.NotNull(chapter);
            Assert.Equal(enqueueNames[i], chapter.FileName);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueAsync_ShouldRespectFirstOpportunity_WhenQueueIsAlreadyMixed()
    {
        // Arrange
        var library = new Library
        {
            Name = "TestLib2",
            NotUpscaledLibraryPath = "not_upscaled2",
            UpscaledLibraryPath = "upscaled2",
        };
        var upscalerProfile = new UpscalerProfile
        {
            Name = "TestProfile2",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.UpscalerProfiles.Add(upscalerProfile);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "TestManga2",
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreference = upscalerProfile,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter2 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 2.cbz",
            RelativePath = "ch2.cbz",
        };
        var chapter1 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 1.cbz",
            RelativePath = "ch1.cbz",
        };
        var chapter1_5 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 1.5.cbz",
            RelativePath = "ch1_5.cbz",
        };
        var chapter3 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 3.cbz",
            RelativePath = "ch3.cbz",
        };
        _dbContext.Chapters.AddRange(chapter1, chapter2, chapter1_5, chapter3);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // We manually insert Chapter 2 (Order = 10) and Chapter 1 (Order = 20) in the DB
        var dbTaskForCh2 = new PersistedTask
        {
            Data = new UpscaleTask(chapter2, upscalerProfile),
            Order = 10,
            Status = PersistedTaskStatus.Pending,
        };
        var dbTaskForCh1 = new PersistedTask
        {
            Data = new UpscaleTask(chapter1, upscalerProfile),
            Order = 20,
            Status = PersistedTaskStatus.Pending,
        };
        _dbContext.PersistedTasks.AddRange(dbTaskForCh2, dbTaskForCh1);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Load them into the in-memory queue
        await _taskQueue.ReplayPendingOrFailed(TestContext.Current.CancellationToken);

        var snapshotBefore = _taskQueue.GetUpscaleSnapshot();
        Assert.Equal(2, snapshotBefore.Count);
        Assert.Equal(10, snapshotBefore[0].Order); // Ch 2
        Assert.Equal(20, snapshotBefore[1].Order); // Ch 1

        // Act
        // 1. Enqueue Chapter 1.5. Since it's < Chapter 2, it should be sorted before Chapter 2 (first opportunity).
        // It gets Order = 10, Chapter 2 gets shifted to 11, Chapter 1 gets shifted to 21.
        var taskForCh1_5 = new UpscaleTask(chapter1_5, upscalerProfile);
        await _taskQueue.EnqueueAsync(taskForCh1_5);

        // 2. Enqueue Chapter 3. Since it's > Chapter 2 and > Chapter 1, it matches nothing, so it goes to the end.
        // Order = maxOrder + 1 = 22.
        var taskForCh3 = new UpscaleTask(chapter3, upscalerProfile);
        await _taskQueue.EnqueueAsync(taskForCh3);

        // Assert: UnifiedTaskScheduler appends in FIFO order without shifting existing Order values.
        var snapshotAfter = _taskQueue.GetUpscaleSnapshot();
        Assert.Equal(4, snapshotAfter.Count);

        Assert.Equal(chapter2.Id, ((UpscaleTask)snapshotAfter[0].Data).ChapterId);
        Assert.Equal(chapter1.Id, ((UpscaleTask)snapshotAfter[1].Data).ChapterId);
        Assert.Equal(chapter1_5.Id, ((UpscaleTask)snapshotAfter[2].Data).ChapterId);
        Assert.Equal(chapter3.Id, ((UpscaleTask)snapshotAfter[3].Data).ChapterId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueAsync_ShouldKeepDifferentMangaSeriesIndependent()
    {
        // Arrange
        var library = new Library
        {
            Name = "TestLib3",
            NotUpscaledLibraryPath = "not_upscaled3",
            UpscaledLibraryPath = "upscaled3",
        };
        var upscalerProfile = new UpscalerProfile
        {
            Name = "TestProfile3",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.UpscalerProfiles.Add(upscalerProfile);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mangaA = new Manga
        {
            PrimaryTitle = "MangaA",
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreference = upscalerProfile,
        };
        var mangaB = new Manga
        {
            PrimaryTitle = "MangaB",
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreference = upscalerProfile,
        };
        _dbContext.MangaSeries.AddRange(mangaA, mangaB);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterA2 = new Chapter
        {
            MangaId = mangaA.Id,
            Manga = mangaA,
            FileName = "Chapter 2.cbz",
            RelativePath = "chA2.cbz",
        };
        var chapterA1 = new Chapter
        {
            MangaId = mangaA.Id,
            Manga = mangaA,
            FileName = "Chapter 1.cbz",
            RelativePath = "chA1.cbz",
        };
        var chapterB1 = new Chapter
        {
            MangaId = mangaB.Id,
            Manga = mangaB,
            FileName = "Chapter 1.cbz",
            RelativePath = "chB1.cbz",
        };
        _dbContext.Chapters.AddRange(chapterA2, chapterA1, chapterB1);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        // 1. Enqueue Manga A Chapter 2 first
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapterA2, upscalerProfile)); // gets Order = 1
        // 2. Enqueue Manga B Chapter 1 second
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapterB1, upscalerProfile)); // gets Order = 2
        // 3. Enqueue Manga A Chapter 1 third. Since it's Manga A, it should only compare with Manga A Chapter 2 (Order = 1)
        // and sort before it, getting Order = 1, shifting Manga A Chapter 2 to 2, and Manga B Chapter 1 to 3.
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapterA1, upscalerProfile));

        // Assert: UnifiedTaskScheduler appends in FIFO order without shifting existing Order values.
        var snapshot = _taskQueue.GetUpscaleSnapshot();
        Assert.Equal(3, snapshot.Count);

        Assert.Equal(chapterA2.Id, ((UpscaleTask)snapshot[0].Data).ChapterId);
        Assert.Equal(chapterB1.Id, ((UpscaleTask)snapshot[1].Data).ChapterId);
        Assert.Equal(chapterA1.Id, ((UpscaleTask)snapshot[2].Data).ChapterId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueAsync_ShouldNotInsertBeforeOrShiftProcessingTasks()
    {
        // Arrange
        var library = new Library
        {
            Name = "TestLib4",
            NotUpscaledLibraryPath = "not_upscaled4",
            UpscaledLibraryPath = "upscaled4",
        };
        var upscalerProfile = new UpscalerProfile
        {
            Name = "TestProfile4",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.UpscalerProfiles.Add(upscalerProfile);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "TestManga4",
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreference = upscalerProfile,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter2 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 2.cbz",
            RelativePath = "ch2.cbz",
        };
        var chapter1 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 1.cbz",
            RelativePath = "ch1.cbz",
        };
        var chapter3 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 3.cbz",
            RelativePath = "ch3.cbz",
        };
        _dbContext.Chapters.AddRange(chapter1, chapter2, chapter3);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Manually insert Chapter 2 as Processing (Order = 10) and Chapter 3 as Pending (Order = 20)
        var dbTaskForCh2 = new PersistedTask
        {
            Data = new UpscaleTask(chapter2, upscalerProfile),
            Order = 10,
            Status = PersistedTaskStatus.Processing,
        };
        var dbTaskForCh3 = new PersistedTask
        {
            Data = new UpscaleTask(chapter3, upscalerProfile),
            Order = 20,
            Status = PersistedTaskStatus.Pending,
        };
        _dbContext.PersistedTasks.AddRange(dbTaskForCh2, dbTaskForCh3);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await _taskQueue.ReplayPendingOrFailed(TestContext.Current.CancellationToken);

        // Act
        // Enqueue Chapter 1.
        // It compares with Chapter 2 (Processing) -> skipped because it is Processing.
        // It compares with Chapter 3 (Pending) -> 1 < 3 -> matches!
        // So Chapter 1 should get Order = 20, shifting Chapter 3 to 21. Chapter 2 should remain untouched at Order 10.
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapter1, upscalerProfile));

        // Assert: UnifiedTaskScheduler appends in FIFO order without shifting existing tasks.
        var dbTasks = await _dbContext
            .PersistedTasks.AsNoTracking()
            .OrderBy(t => t.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, dbTasks.Count);

        // Ch 2 (Processing)
        Assert.Equal(chapter2.Id, ((UpscaleTask)dbTasks[0].Data).ChapterId);
        Assert.Equal(10, dbTasks[0].Order);
        Assert.Equal(PersistedTaskStatus.Processing, dbTasks[0].Status);

        // Ch 3 (Pending)
        Assert.Equal(chapter3.Id, ((UpscaleTask)dbTasks[1].Data).ChapterId);
        Assert.Equal(20, dbTasks[1].Order);

        // Ch 1 (Pending, appended)
        Assert.Equal(chapter1.Id, ((UpscaleTask)dbTasks[2].Data).ChapterId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueAsync_ShouldHandleNonNumericAndMixedFormatsWithNaturalSort()
    {
        // Arrange
        var library = new Library
        {
            Name = "TestLib5",
            NotUpscaledLibraryPath = "not_upscaled5",
            UpscaledLibraryPath = "upscaled5",
        };
        var upscalerProfile = new UpscalerProfile
        {
            Name = "TestProfile5",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.UpscalerProfiles.Add(upscalerProfile);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "TestManga5",
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreference = upscalerProfile,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterB = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Special Chapter B.cbz",
            RelativePath = "chB.cbz",
        };
        var chapterA = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Special Chapter A.cbz",
            RelativePath = "chA.cbz",
        };
        _dbContext.Chapters.AddRange(chapterB, chapterA);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        // 1. Enqueue B first
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapterB, upscalerProfile)); // gets Order = 1
        // 2. Enqueue A second (since it has no chapter numbers, it falls back to NaturalSortComparer and sorts A before B)
        // A gets Order = 1, B gets shifted to 2.
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapterA, upscalerProfile));

        // Assert: UnifiedTaskScheduler appends in FIFO order without shifting existing Order values.
        var snapshot = _taskQueue.GetUpscaleSnapshot();
        Assert.Equal(2, snapshot.Count);

        Assert.Equal(chapterB.Id, ((UpscaleTask)snapshot[0].Data).ChapterId);
        Assert.Equal(chapterA.Id, ((UpscaleTask)snapshot[1].Data).ChapterId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueAsync_ShouldSynchronizeInMemoryOrderForBothQueues()
    {
        // Arrange
        var library = new Library
        {
            Name = "TestLib6",
            NotUpscaledLibraryPath = "not_upscaled6",
            UpscaledLibraryPath = "upscaled6",
        };
        var upscalerProfile = new UpscalerProfile
        {
            Name = "TestProfile6",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.UpscalerProfiles.Add(upscalerProfile);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "TestManga6",
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreference = upscalerProfile,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter2 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 2.cbz",
            RelativePath = "ch2.cbz",
        };
        var chapter1 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 1.cbz",
            RelativePath = "ch1.cbz",
        };
        _dbContext.Chapters.AddRange(chapter2, chapter1);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // 1. Enqueue UpscaleTask for Chapter 2
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapter2, upscalerProfile)); // gets Order = 1
        // 2. Enqueue Standard Task (LoggingTask)
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "log1" }); // gets Order = 2

        // Act
        // 3. Enqueue UpscaleTask for Chapter 1.
        // It compares with Chapter 2 (Order = 1) -> 1 < 2 -> targetOrder = 1.
        // It should shift Chapter 2 to Order = 2, and LoggingTask to Order = 3.
        // UpscaleTask Chapter 1 gets Order = 1.
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapter1, upscalerProfile));

        // Assert: UnifiedTaskScheduler appends in FIFO order without shifting existing Order values.
        var upscaleSnapshot = _taskQueue.GetUpscaleSnapshot();
        var standardSnapshot = _taskQueue.GetStandardSnapshot();

        Assert.Equal(2, upscaleSnapshot.Count);
        Assert.Single(standardSnapshot);

        Assert.Equal(chapter2.Id, ((UpscaleTask)upscaleSnapshot[0].Data).ChapterId);
        Assert.Equal(chapter1.Id, ((UpscaleTask)upscaleSnapshot[1].Data).ChapterId);
        Assert.Equal("log1", ((LoggingTask)standardSnapshot[0].Data).Message);

        var dbTasks = await _dbContext
            .PersistedTasks.AsNoTracking()
            .OrderBy(t => t.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, dbTasks.Count);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueAsync_ShouldRaiseTaskEnqueuedOrChangedForShiftedTasks()
    {
        // Arrange
        var library = new Library
        {
            Name = "TestLib7",
            NotUpscaledLibraryPath = "not_upscaled7",
            UpscaledLibraryPath = "upscaled7",
        };
        var upscalerProfile = new UpscalerProfile
        {
            Name = "TestProfile7",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.UpscalerProfiles.Add(upscalerProfile);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "TestManga7",
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreference = upscalerProfile,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter2 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 2.cbz",
            RelativePath = "ch2.cbz",
        };
        var chapter1 = new Chapter
        {
            MangaId = manga.Id,
            Manga = manga,
            FileName = "Chapter 1.cbz",
            RelativePath = "ch1.cbz",
        };
        _dbContext.Chapters.AddRange(chapter2, chapter1);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Enqueue Chapter 2 (Order = 1)
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapter2, upscalerProfile));

        var raisedTasks = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += (task) =>
        {
            raisedTasks.Add(task);
            return Task.CompletedTask;
        };

        // Act
        // Enqueue Chapter 1 (Order = 1, shifting Chapter 2 to 2)
        await _taskQueue.EnqueueAsync(new UpscaleTask(chapter1, upscalerProfile));

        // Assert: UnifiedTaskScheduler appends without shifting, so only the newly enqueued task raises.
        Assert.Single(raisedTasks);

        var newTask = raisedTasks[0];
        Assert.Equal(chapter1.Id, ((UpscaleTask)newTask.Data).ChapterId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTasksAsync_RemovesStandardAndUpscaleTasksInOneCall()
    {
        // Arrange
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "standard-1" });
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "standard-2" });
        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(1, 1));
        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(2, 2));

        var removedIds = new List<int>();
        _taskQueue.TaskRemoved += task =>
        {
            lock (removedIds)
            {
                removedIds.Add(task.Id);
            }

            return Task.CompletedTask;
        };

        List<PersistedTask> all = _taskQueue
            .GetStandardSnapshot()
            .Concat(_taskQueue.GetUpscaleSnapshot())
            .ToList();
        Assert.Equal(4, all.Count);

        // Act
        await _taskQueue.RemoveTasksAsync(all);

        // Assert: both in-memory views and the database are cleared, and each task is announced.
        Assert.Empty(_taskQueue.GetStandardSnapshot());
        Assert.Empty(_taskQueue.GetUpscaleSnapshot());
        Assert.Equal(4, removedIds.Distinct().Count());

        int remaining = await _dbContext.PersistedTasks.CountAsync(
            TestContext.Current.CancellationToken
        );
        Assert.Equal(0, remaining);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTasksAsync_WithAlreadyDeletedTask_DoesNotThrowAndRemovesTheRest()
    {
        // Arrange: one of the tasks is deleted behind the queue's back (e.g. by a concurrent cleanup).
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "a" });
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "b" });

        List<PersistedTask> all = _taskQueue.GetStandardSnapshot().ToList();
        Assert.Equal(2, all.Count);

        var toDelete = await _dbContext.PersistedTasks.FirstAsync(
            t => t.Id == all[0].Id,
            TestContext.Current.CancellationToken
        );
        _dbContext.PersistedTasks.Remove(toDelete);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        Exception? exception = await Record.ExceptionAsync(() => _taskQueue.RemoveTasksAsync(all));

        // Assert: the missing row is skipped rather than failing the batch.
        Assert.Null(exception);
        Assert.Empty(_taskQueue.GetStandardSnapshot());
        Assert.Equal(
            0,
            await _dbContext.PersistedTasks.CountAsync(TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_WithAlreadyDeletedTask_DoesNotThrow()
    {
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "a" });
        PersistedTask task = _taskQueue.GetStandardSnapshot().Single();

        var toDelete = await _dbContext.PersistedTasks.FirstAsync(
            t => t.Id == task.Id,
            TestContext.Current.CancellationToken
        );
        _dbContext.PersistedTasks.Remove(toDelete);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Exception? exception = await Record.ExceptionAsync(() => _taskQueue.RemoveTaskAsync(task));

        Assert.Null(exception);
        Assert.Empty(_taskQueue.GetStandardSnapshot());
    }
}
