using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.Analysis;

public class SplitProcessingServiceTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<SplitProcessingService> _logger;
    private readonly UnifiedTaskScheduler _taskScheduler;
    private readonly ServiceProvider _serviceProvider;
    private readonly IFileSystem _fileSystem;
    private readonly ISplitProcessingStateManager _stateManager;
    private readonly ILogger<SplitProcessingStateManager> _stateManagerLogger;
    private readonly SplitProcessingService _service;
    private readonly List<string> _tempDirectories = [];

    public SplitProcessingServiceTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        _logger = Substitute.For<ILogger<SplitProcessingService>>();
        var factory = _testDb.CreateFactory();
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(factory);
        services.AddScoped(sp =>
            sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext()
        );
        services.AddTestUnifiedTaskScheduler();
        _serviceProvider = services.BuildServiceProvider();
        _taskScheduler = TestSchedulerFactory.Create(_serviceProvider);
        _fileSystem = Substitute.For<IFileSystem>();
        _stateManagerLogger = Substitute.For<ILogger<SplitProcessingStateManager>>();
        _stateManager = new SplitProcessingStateManager(factory, _stateManagerLogger);

        _service = new SplitProcessingService(
            factory,
            _logger,
            _fileSystem,
            _stateManager,
            _taskScheduler
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        await _testDb.DisposeAsync();

        foreach (var directory in _tempDirectories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp directory must not fail an otherwise passing test run.
            }
        }
    }

    [Fact]
    public async Task ProcessDetectionResultsAsync_OnlySavesResultsWithSplits()
    {
        // Arrange
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/path",
            StripDetectionMode = StripDetectionMode.DetectOnly,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            LibraryId = library.Id,
            Library = library,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = "manga/chapter1.cbz",
            MangaId = manga.Id,
            Manga = manga,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var results = new List<SplitDetectionResult>
        {
            // Image with splits - should be saved
            new()
            {
                ImagePath = "/test/page1.png",
                OriginalHeight = 1000,
                OriginalWidth = 500,
                Splits =
                [
                    new DetectedSplit { YOriginal = 500, Confidence = 0.9 },
                    new DetectedSplit { YOriginal = 750, Confidence = 0.85 },
                ],
                Count = 2,
            },
            // Image with no splits - should NOT be saved
            new()
            {
                ImagePath = "/test/page2.png",
                OriginalHeight = 800,
                OriginalWidth = 600,
                Splits = [],
                Count = 0,
            },
            // Another image with splits - should be saved
            new()
            {
                ImagePath = "/test/page3.png",
                OriginalHeight = 1200,
                OriginalWidth = 500,
                Splits = [new DetectedSplit { YOriginal = 600, Confidence = 0.95 }],
                Count = 1,
            },
        };

        // Act
        await _service.ProcessDetectionResultsAsync(
            chapter.Id,
            results,
            1,
            TestContext.Current.CancellationToken
        );

        // Assert
        var findings = await _dbContext
            .StripSplitFindings.Where(f => f.ChapterId == chapter.Id)
            .ToListAsync(TestContext.Current.CancellationToken);

        // Only 2 findings should be saved (page1 and page3 with splits)
        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => f.PageFileName == "page1");
        Assert.Contains(findings, f => f.PageFileName == "page3");
        Assert.DoesNotContain(findings, f => f.PageFileName == "page2");
    }

    [Fact]
    public async Task ProcessDetectionResultsAsync_EnqueuesApplyTask_WhenSplitsExistAndModeIsDetectAndApply()
    {
        // Arrange
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/path",
            StripDetectionMode = StripDetectionMode.DetectAndApply,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            LibraryId = library.Id,
            Library = library,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = "manga/chapter1.cbz",
            MangaId = manga.Id,
            Manga = manga,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var results = new List<SplitDetectionResult>
        {
            new()
            {
                ImagePath = "/test/page1.png",
                OriginalHeight = 1000,
                OriginalWidth = 500,
                Splits = [new DetectedSplit { YOriginal = 500, Confidence = 0.9 }],
                Count = 1,
            },
        };

        // Act
        await _service.ProcessDetectionResultsAsync(
            chapter.Id,
            results,
            1,
            TestContext.Current.CancellationToken
        );

        // Assert
        var tasks = await _dbContext.PersistedTasks.ToListAsync(
            TestContext.Current.CancellationToken
        );
        Assert.Single(tasks, t => t.Data is ApplySplitsTask);

        var state = await _dbContext.ChapterSplitProcessingStates.FirstOrDefaultAsync(
            s => s.ChapterId == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(state);
        Assert.Equal(SplitProcessingStatus.Processing, state.Status);
    }

    [Fact]
    public async Task ProcessDetectionResultsAsync_DoesNotEnqueueApplyTask_WhenNoSplitsExist()
    {
        // Arrange
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/path",
            StripDetectionMode = StripDetectionMode.DetectAndApply,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            LibraryId = library.Id,
            Library = library,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = "manga/chapter1.cbz",
            MangaId = manga.Id,
            Manga = manga,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Results with no splits
        var results = new List<SplitDetectionResult>
        {
            new()
            {
                ImagePath = "/test/page1.png",
                OriginalHeight = 800,
                OriginalWidth = 600,
                Splits = [],
                Count = 0,
            },
        };

        // Act
        await _service.ProcessDetectionResultsAsync(
            chapter.Id,
            results,
            1,
            TestContext.Current.CancellationToken
        );

        // Assert
        // ApplySplitsTask should NOT be enqueued
        var tasks = await _dbContext.PersistedTasks.ToListAsync(
            TestContext.Current.CancellationToken
        );
        Assert.DoesNotContain(tasks, t => t.Data is ApplySplitsTask);

        // But UpscaleTask might be enqueued if upscaling is configured
        var state = await _dbContext.ChapterSplitProcessingStates.FirstOrDefaultAsync(
            s => s.ChapterId == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(state);
        Assert.Equal(SplitProcessingStatus.NoSplitsFound, state.Status);
    }

    [Fact]
    public async Task ProcessDetectionResultsAsync_EnqueuesUpscaleTask_WhenNoSplitsButUpscalingEnabled()
    {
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
            StripDetectionMode = StripDetectionMode.DetectAndApply,
            UpscaleOnIngest = true,
            UpscalerProfileId = profile.Id,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            LibraryId = library.Id,
            Library = library,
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

        // Results with no splits
        var results = new List<SplitDetectionResult>
        {
            new()
            {
                ImagePath = "/test/page1.png",
                OriginalHeight = 800,
                OriginalWidth = 600,
                Splits = [],
                Count = 0,
            },
        };

        // Act
        await _service.ProcessDetectionResultsAsync(
            chapter.Id,
            results,
            1,
            TestContext.Current.CancellationToken
        );

        // Assert
        // ApplySplitsTask should NOT be enqueued
        var tasks = await _dbContext.PersistedTasks.ToListAsync(
            TestContext.Current.CancellationToken
        );
        Assert.DoesNotContain(tasks, t => t.Data is ApplySplitsTask);

        // UpscaleTask should be enqueued since upscaling is enabled
        Assert.Single(tasks, t => t.Data is UpscalePagesTask);
    }

    [Fact]
    public async Task ProcessDetectionResultsAsync_SetsStatusToFailed_WhenAllResultsHaveErrors()
    {
        // Arrange
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/path",
            StripDetectionMode = StripDetectionMode.DetectOnly,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            LibraryId = library.Id,
            Library = library,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter { FileName = "Test.cbz", Manga = manga };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // All results have errors - complete failure
        var results = new List<SplitDetectionResult>
        {
            new() { ImagePath = "page1.png", Error = "Something went wrong" },
            new() { ImagePath = "page2.png", Error = "Another error" },
        };

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ProcessDetectionResultsAsync(
                chapter.Id,
                results,
                1,
                TestContext.Current.CancellationToken
            )
        );

        // Assert
        var state = await _dbContext.ChapterSplitProcessingStates.FirstAsync(
            s => s.ChapterId == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(SplitProcessingStatus.Failed, state.Status);

        // The failure has to record the version it failed against: without it ShouldProcessAsync cannot
        // tell that the chapter already failed for this detector and the integrity sweep re-runs it every
        // three hours. The stored reason is a summary for a human, not the decoder's raw output: that
        // names the extraction directory the task deletes and is only kept in the log.
        Assert.Equal(1, state.FailedDetectorVersion);
        Assert.Equal(
            "2 pages could not be processed (page1.png, page2.png).",
            state.FailureMessage
        );
        Assert.DoesNotContain("Something went wrong", state.FailureMessage);

        // Ensure no findings were saved
        var findings = await _dbContext
            .StripSplitFindings.Where(f => f.ChapterId == chapter.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Empty(findings);

        // Ensure UpscaleTask was NOT enqueued
        var tasks = await _dbContext.PersistedTasks.ToListAsync(
            TestContext.Current.CancellationToken
        );
        Assert.DoesNotContain(tasks, t => t.Data is UpscaleTask);
    }

    [Fact]
    public async Task ProcessDetectionResultsAsync_WhenOneResultErrorsAndOthersHaveNoSplits_IsNotATerminalFailure()
    {
        // One page cannot be detected and every other page legitimately has no page break — the common
        // shape of a healthy chapter with one unreadable page. It must not be terminal: SetFailedAsync
        // is reserved for a total detection failure, and DetectSplitCandidatesTask.RetryFor is 1, so the
        // old condition (fail whenever there were failures and no splits) abandoned the chapter on the
        // next attempt because of an unrelated page's error.
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/path",
            StripDetectionMode = StripDetectionMode.DetectAndApply,
            UpscaleOnIngest = true,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter { FileName = "Test.cbz", Manga = manga };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Page 1 succeeded with 0 splits, but Page 2 failed with an error
        var results = new List<SplitDetectionResult>
        {
            new()
            {
                ImagePath = "page1.png",
                Splits = [],
                OriginalHeight = 400,
                OriginalWidth = 800,
            },
            new() { ImagePath = "page2.png", Error = "detection process crashed" },
        };

        // Act
        await _service.ProcessDetectionResultsAsync(
            chapter.Id,
            results,
            1,
            TestContext.Current.CancellationToken
        );

        // Assert
        var state = await _dbContext.ChapterSplitProcessingStates.FirstAsync(
            s => s.ChapterId == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(SplitProcessingStatus.NoSplitsFound, state.Status);

        // A partial failure only skips the bad page, so it must not leave a terminal marker behind: doing
        // so would suppress re-detection of a chapter that is not actually failing.
        Assert.Null(state.FailedDetectorVersion);
        Assert.Null(state.FailureMessage);

        // Neither the errored page nor the split-free page is saved as a finding.
        var findings = await _dbContext
            .StripSplitFindings.Where(f => f.ChapterId == chapter.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Empty(findings);

        // No UpscalerProfile is configured, so proceeding with upscaling enqueues nothing.
        var tasks = await _dbContext.PersistedTasks.ToListAsync(
            TestContext.Current.CancellationToken
        );
        Assert.DoesNotContain(tasks, t => t.Data is UpscaleTask);
    }

    [Fact]
    public async Task ProcessDetectionResultsAsync_ContinuesProcessing_WhenSomeResultsHaveErrors()
    {
        // Arrange
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/path",
            StripDetectionMode = StripDetectionMode.DetectOnly,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            LibraryId = library.Id,
            Library = library,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter { FileName = "Test.cbz", Manga = manga };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Some results have errors, but some succeed - partial failure
        var results = new List<SplitDetectionResult>
        {
            new() { ImagePath = "page1.png", Error = "Corrupt image file" },
            new()
            {
                ImagePath = "page2.png",
                Splits = [],
                OriginalHeight = 800,
                OriginalWidth = 600,
            },
            new()
            {
                ImagePath = "page3.png",
                Splits = [new DetectedSplit { YOriginal = 400, Confidence = 0.9 }],
                OriginalHeight = 1000,
                OriginalWidth = 500,
            },
        };

        // Act
        await _service.ProcessDetectionResultsAsync(
            chapter.Id,
            results,
            1,
            TestContext.Current.CancellationToken
        );

        // Assert
        var state = await _dbContext.ChapterSplitProcessingStates.FirstAsync(
            s => s.ChapterId == chapter.Id,
            TestContext.Current.CancellationToken
        );
        // Should be Detected because we found splits in page3
        Assert.Equal(SplitProcessingStatus.Detected, state.Status);

        // Should save finding for page3 (has splits), but not page1 (error) or page2 (no splits)
        var findings = await _dbContext
            .StripSplitFindings.Where(f => f.ChapterId == chapter.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Single(findings);
        Assert.Equal("page3", findings[0].PageFileName);
    }

    [Fact]
    public async Task ProcessDetectionResultsAsync_WhenEveryPageFails_RecordsTheChapterFileSignature()
    {
        // The verdict belongs to the bytes it was made on: the sweep compares this signature against the
        // file before honouring the failure, so a re-downloaded chapter is re-detected. Recording nothing
        // here would suppress a repaired file forever.
        var libraryPath = Path.Combine(
            Path.GetTempPath(),
            "mangaingest-split-service",
            Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(libraryPath);
        _tempDirectories.Add(libraryPath);

        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = libraryPath,
            StripDetectionMode = StripDetectionMode.DetectOnly,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter
        {
            FileName = "ch1.cbz",
            RelativePath = "ch1.cbz",
            Manga = manga,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(libraryPath, chapter.RelativePath);
        await File.WriteAllTextAsync(
            chapterPath,
            "a structurally valid archive with a zero-byte page",
            TestContext.Current.CancellationToken
        );
        var fileInfo = new FileInfo(chapterPath);

        var results = new List<SplitDetectionResult>
        {
            new()
            {
                ImagePath = Path.Combine(libraryPath, "001.jpg"),
                Error = "unable to load from file; is not a known file format",
            },
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ProcessDetectionResultsAsync(
                chapter.Id,
                results,
                2,
                TestContext.Current.CancellationToken
            )
        );

        var state = await _dbContext.ChapterSplitProcessingStates.FirstAsync(
            s => s.ChapterId == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(2, state.FailedDetectorVersion);
        Assert.Equal((long?)fileInfo.Length, state.FailedFileLength);
        Assert.Equal((long?)fileInfo.LastWriteTimeUtc.Ticks, state.FailedFileLastWriteUtcTicks);

        // One failing page reads as a statement about that page, with the directory the decoder named
        // dropped: it no longer exists by the time anyone reads this.
        Assert.Equal("The detector could not process 001.jpg.", state.FailureMessage);
        Assert.DoesNotContain(libraryPath, state.FailureMessage);
    }

    [Fact]
    public async Task ProcessDetectionResultsAsync_UsesFreshFactoryContextAndReplacesExistingFindings()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library
        {
            Name = "Fresh Context Library",
            NotUpscaledLibraryPath = "/test/path",
            StripDetectionMode = StripDetectionMode.DetectOnly,
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(ct);
        var manga = new Manga
        {
            PrimaryTitle = "Fresh Context Manga",
            Library = library,
            LibraryId = library.Id,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);
        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = "manga/chapter1.cbz",
            Manga = manga,
            MangaId = manga.Id,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);

        var factory = _testDb.CreateFactory();
        var service = new SplitProcessingService(
            factory,
            _logger,
            _fileSystem,
            _stateManager,
            _taskScheduler
        );
        await using ApplicationDbContext observer = _testDb.CreateContext();

        await service.ProcessDetectionResultsAsync(
            chapter.Id,
            [
                new SplitDetectionResult
                {
                    ImagePath = "/test/page1.png",
                    OriginalHeight = 1000,
                    OriginalWidth = 500,
                    Splits = [new DetectedSplit { YOriginal = 500, Confidence = 0.9 }],
                    Count = 1,
                },
            ],
            1,
            ct
        );
        int afterFirst = factory.CreatedCount;
        Assert.True(afterFirst >= 1);
        int beforeSecond = factory.CreatedCount;

        await service.ProcessDetectionResultsAsync(
            chapter.Id,
            [
                new SplitDetectionResult
                {
                    ImagePath = "/test/page2.png",
                    OriginalHeight = 1000,
                    OriginalWidth = 500,
                    Splits = [new DetectedSplit { YOriginal = 600, Confidence = 0.9 }],
                    Count = 1,
                },
            ],
            2,
            ct
        );

        Assert.True(factory.CreatedCount > beforeSecond);
        await using ApplicationDbContext verify = _testDb.CreateContext();
        List<StripSplitFinding> findings = await verify
            .StripSplitFindings.Where(f => f.ChapterId == chapter.Id)
            .ToListAsync(ct);
        StripSplitFinding finding = Assert.Single(findings);
        Assert.Equal("page2", finding.PageFileName);
        Assert.Equal(2, finding.DetectorVersion);
        Assert.Empty(observer.ChangeTracker.Entries());
    }

    [Fact]
    public async Task GetSplitFindingsAsync_CreatesFreshContextAndHonorsCancellation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library
        {
            Name = "Findings Library",
            NotUpscaledLibraryPath = "/test/path",
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(ct);
        var manga = new Manga
        {
            PrimaryTitle = "Findings Manga",
            Library = library,
            LibraryId = library.Id,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);
        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = "manga/chapter1.cbz",
            Manga = manga,
            MangaId = manga.Id,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);
        _dbContext.StripSplitFindings.Add(
            new StripSplitFinding
            {
                ChapterId = chapter.Id,
                PageFileName = "page1",
                SplitJson = "{}",
                DetectorVersion = 1,
                CreatedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(ct);

        var factory = _testDb.CreateFactory();
        var service = new SplitProcessingService(
            factory,
            _logger,
            _fileSystem,
            _stateManager,
            _taskScheduler
        );

        List<StripSplitFinding> findings = await service.GetSplitFindingsAsync(chapter.Id, ct);
        Assert.Single(findings);
        Assert.Equal("page1", findings[0].PageFileName);
        Assert.True(factory.CreatedCount >= 1);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetSplitFindingsAsync(chapter.Id, cancelled.Token)
        );
    }
}
