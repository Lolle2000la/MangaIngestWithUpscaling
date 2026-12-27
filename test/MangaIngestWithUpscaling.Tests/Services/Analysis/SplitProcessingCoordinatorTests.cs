using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.Analysis;

public class SplitProcessingCoordinatorTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _dbContext;
    private readonly ITaskQueue _taskQueue;
    private readonly IChapterChangedNotifier _chapterChangedNotifier;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<SplitProcessingCoordinator> _logger;
    private readonly ISplitProcessingStateManager _stateManager;
    private readonly ILogger<SplitProcessingStateManager> _stateManagerLogger;
    private readonly SplitProcessingCoordinator _coordinator;
    private readonly List<string> _tempDirectories = [];

    public SplitProcessingCoordinatorTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        _taskQueue = Substitute.For<ITaskQueue>();
        _chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        _fileSystem = Substitute.For<IFileSystem>();
        _logger = Substitute.For<ILogger<SplitProcessingCoordinator>>();
        _stateManagerLogger = Substitute.For<ILogger<SplitProcessingStateManager>>();
        _stateManager = new SplitProcessingStateManager(
            _testDb.CreateFactory(),
            _stateManagerLogger
        );

        _coordinator = new SplitProcessingCoordinator(
            _testDb.CreateFactory(),
            _taskQueue,
            _chapterChangedNotifier,
            _fileSystem,
            _logger,
            _stateManager
        );
    }

    public async ValueTask DisposeAsync()
    {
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

    private async Task<Chapter> CreateChapterAsync()
    {
        var library = new Library { Name = "Test Lib" };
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
            FileName = "ch1.zip",
            MangaId = manga.Id,
            Manga = manga,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        return chapter;
    }

    /// <summary>
    /// A chapter whose archive really exists on disk, so the file signature the failure marker stores can
    /// be compared against it. The bytes are not a valid archive: nothing here opens the file, and a
    /// chapter that cannot be read is the shape the suppression exists for.
    /// </summary>
    private async Task<(Chapter Chapter, string ChapterPath)> CreateChapterWithFileAsync(
        string content = "not a zip"
    )
    {
        var libraryPath = Path.Combine(
            Path.GetTempPath(),
            "mangaingest-split-coordinator",
            Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(libraryPath);
        _tempDirectories.Add(libraryPath);

        var library = new Library { Name = "Test Lib", NotUpscaledLibraryPath = libraryPath };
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
            FileName = "ch1.zip",
            RelativePath = "ch1.zip",
            MangaId = manga.Id,
            Manga = manga,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(libraryPath, chapter.RelativePath);
        await File.WriteAllTextAsync(chapterPath, content, TestContext.Current.CancellationToken);

        return (chapter, chapterPath);
    }

    [Fact]
    public async Task EnqueueDetectionIfPlausibleAsync_ConcurrentCallersForSameChapter_EnqueueExactlyOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (chapter, _) = await CreateChapterWithFileAsync();
        var queue = new PersistingDelayTaskQueue(_dbContext, TimeSpan.FromMilliseconds(150));
        var coordinator = new SplitProcessingCoordinator(
            _testDb.CreateFactory(),
            queue,
            _chapterChangedNotifier,
            _fileSystem,
            _logger,
            _stateManager
        );
        using var start = new ManualResetEventSlim(false);
        Task<bool> first = Task.Run(
            () =>
            {
                start.Wait(ct);
                return coordinator.EnqueueDetectionIfPlausibleAsync(
                    chapter.Id,
                    cancellationToken: ct
                );
            },
            ct
        );
        Task<bool> second = Task.Run(
            () =>
            {
                start.Wait(ct);
                return coordinator.EnqueueDetectionIfPlausibleAsync(
                    chapter.Id,
                    cancellationToken: ct
                );
            },
            ct
        );
        start.Set();

        bool[] results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal([true, true], results);
        Assert.Equal(1, queue.Enqueued);
        Assert.Equal(
            1,
            await _dbContext.PersistedTasks.CountAsync(
                task => task.Status == PersistedTaskStatus.Pending,
                ct
            )
        );
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenNoStateExists()
    {
        // Arrange
        var chapterId = 1;

        // Act
        var result = await _coordinator.ShouldProcessAsync(
            chapterId,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenVersionIsOld()
    {
        // Arrange
        var chapter = await CreateChapterAsync();
        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION - 1,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsFalse_WhenVersionIsCurrent()
    {
        // Arrange
        var chapter = await CreateChapterAsync();
        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsFalse_WhenTheFailureMarkerMatchesTheCurrentFile()
    {
        // The integrity sweep runs every three hours; without this gate a chapter whose every page failed
        // detection at the current detector version enqueued a fresh task forever, because SetFailedAsync
        // never advances LastProcessedDetectorVersion. The marker has to match the file on disk too.
        var (chapter, chapterPath) = await CreateChapterWithFileAsync();
        var signature = ChapterFileSignature.TryCapture(chapterPath)!.Value;

        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = 0,
                Status = SplitProcessingStatus.Failed,
                FailedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION,
                FailureMessage = "ch1.zip is not a decodable image.",
                FailedFileLength = signature.Length,
                FailedFileLastWriteUtcTicks = signature.LastWriteUtcTicks,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.False(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenOnlyTheLastWriteTimeChanged()
    {
        // Isolates the mtime half of the signature: the replacement has the same length, so a comparison
        // that only looked at file size would keep honouring a verdict about different bytes.
        var (chapter, chapterPath) = await CreateChapterWithFileAsync("aaaaaa");
        var failedSignature = ChapterFileSignature.TryCapture(chapterPath)!.Value;

        await File.WriteAllTextAsync(chapterPath, "bbbbbb", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(chapterPath, new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var currentSignature = ChapterFileSignature.TryCapture(chapterPath)!.Value;
        Assert.Equal(failedSignature.Length, currentSignature.Length);
        Assert.NotEqual(failedSignature.LastWriteUtcTicks, currentSignature.LastWriteUtcTicks);

        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = 0,
                Status = SplitProcessingStatus.Failed,
                FailedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION,
                FailureMessage = "ch1.zip is not a decodable image.",
                FailedFileLength = failedSignature.Length,
                FailedFileLastWriteUtcTicks = failedSignature.LastWriteUtcTicks,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenOnlyTheLengthChanged()
    {
        // Isolates the length half: the timestamp is pinned back to the recorded one, so a comparison that
        // only looked at the last-write time would keep honouring the old verdict.
        var (chapter, chapterPath) = await CreateChapterWithFileAsync("aaaaaa");
        var failedSignature = ChapterFileSignature.TryCapture(chapterPath)!.Value;

        await File.WriteAllTextAsync(
            chapterPath,
            "bbbbbbbbbbbb",
            TestContext.Current.CancellationToken
        );
        File.SetLastWriteTimeUtc(
            chapterPath,
            new DateTime(failedSignature.LastWriteUtcTicks, DateTimeKind.Utc)
        );

        var currentSignature = ChapterFileSignature.TryCapture(chapterPath)!.Value;
        Assert.NotEqual(failedSignature.Length, currentSignature.Length);
        Assert.Equal(failedSignature.LastWriteUtcTicks, currentSignature.LastWriteUtcTicks);

        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = 0,
                Status = SplitProcessingStatus.Failed,
                FailedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION,
                FailureMessage = "ch1.zip is not a decodable image.",
                FailedFileLength = failedSignature.Length,
                FailedFileLastWriteUtcTicks = failedSignature.LastWriteUtcTicks,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenTheFileWasReplacedAfterTheFailure()
    {
        // Re-downloading a repaired chapter overwrites the file in place, and nothing else tracks the
        // bytes: no size or mtime is stored anywhere, and Chapter.ModifiedAt only follows DB writes. The
        // marker records the file it judged, so a replaced file must be re-detected.
        var (chapter, chapterPath) = await CreateChapterWithFileAsync("not a zip");
        var failedSignature = ChapterFileSignature.TryCapture(chapterPath)!.Value;

        await File.WriteAllTextAsync(
            chapterPath,
            "repaired bytes that are longer than the originale",
            TestContext.Current.CancellationToken
        );
        File.SetLastWriteTimeUtc(chapterPath, DateTime.UtcNow.AddMinutes(5));

        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = 0,
                Status = SplitProcessingStatus.Failed,
                FailedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION,
                FailureMessage = "ch1.zip is not a decodable image.",
                FailedFileLength = failedSignature.Length,
                FailedFileLastWriteUtcTicks = failedSignature.LastWriteUtcTicks,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenTheFailedRowPredatesTheFailureMarker()
    {
        // Every row that was already Failed when the marker was introduced looks like this: no recorded
        // version and no recorded file signature. It must be processed once more so it can record
        // properly, not suppressed by a decision it never made.
        var chapter = await CreateChapterAsync();
        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = 0,
                Status = SplitProcessingStatus.Failed,
                FailedDetectorVersion = null,
                FailureMessage = null,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenTheFailureMarkerHasNoFileSignature()
    {
        // The version matches, but the file was never identified — a failure recorded when the archive's
        // metadata could not be read. Identity is unconfirmed, so it must not suppress: only an exact
        // signature match may.
        var (chapter, _) = await CreateChapterWithFileAsync();

        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = 0,
                Status = SplitProcessingStatus.Failed,
                FailedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION,
                FailureMessage = "ch1.zip is not a decodable image.",
                FailedFileLength = null,
                FailedFileLastWriteUtcTicks = null,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenTheChapterIsNotFailedButAFailureIsRecorded()
    {
        // UpdateStatusAsync can move a row out of Failed and leave the marker behind. The gate must not
        // honour a failure the row's own status disowns.
        var (chapter, chapterPath) = await CreateChapterWithFileAsync();
        var signature = ChapterFileSignature.TryCapture(chapterPath)!.Value;

        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = 0,
                Status = SplitProcessingStatus.Pending,
                FailedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION,
                FailureMessage = "ch1.zip is not a decodable image.",
                FailedFileLength = signature.Length,
                FailedFileLastWriteUtcTicks = signature.LastWriteUtcTicks,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenDetectionFailedAtAnOlderVersion()
    {
        // A detector bump must re-run the chapters that failed against the previous detector: the recorded
        // failure only suppresses the version it was recorded for.
        var (chapter, chapterPath) = await CreateChapterWithFileAsync();
        var signature = ChapterFileSignature.TryCapture(chapterPath)!.Value;

        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = 0,
                Status = SplitProcessingStatus.Failed,
                FailedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION - 1,
                FailureMessage = "ch1.zip is not a decodable image.",
                FailedFileLength = signature.Length,
                FailedFileLastWriteUtcTicks = signature.LastWriteUtcTicks,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsFalse_WhenPendingTaskExistsInPersistedTasks()
    {
        // Arrange
        var chapter = await CreateChapterAsync();
        _dbContext.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new DetectSplitCandidatesTask(
                    chapter.Id,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION
                ),
                Status = PersistedTaskStatus.Pending,
                Order = 1,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task ShouldProcessAsync_ReturnsTrue_WhenCompletedTaskExistsInPersistedTasks()
    {
        // Arrange
        var chapter = await CreateChapterAsync();
        _dbContext.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new DetectSplitCandidatesTask(
                    chapter.Id,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION
                ),
                Status = PersistedTaskStatus.Completed,
                Order = 1,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        var result = await _coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task EnqueueDetectionAsync_EnqueuesTask()
    {
        // Arrange
        var chapterId = 1;

        // Act
        await _coordinator.EnqueueDetectionAsync(
            chapterId,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        await _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<DetectSplitCandidatesTask>(t =>
                    t.ChapterId == chapterId
                    && t.DetectorVersion == SplitDetectionService.CURRENT_DETECTOR_VERSION
                )
            );
    }

    [Theory]
    [InlineData(PersistedTaskStatus.Pending)]
    [InlineData(PersistedTaskStatus.Processing)]
    public async Task EnqueueDetectionIfPlausibleAsync_WhenDetectionTaskAlreadyExists_DoesNotEnqueueASecondTask(
        PersistedTaskStatus existingStatus
    )
    {
        var (chapter, _) = await CreateChapterWithFileAsync();
        _dbContext.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new DetectSplitCandidatesTask(
                    chapter.Id,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION
                ),
                Status = existingStatus,
                Order = 1,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        bool enqueued = await _coordinator.EnqueueDetectionIfPlausibleAsync(
            chapter.Id,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<DetectSplitCandidatesTask>());
        Assert.Equal(
            1,
            await _dbContext.PersistedTasks.CountAsync(
                task => task.Status == existingStatus,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    public async Task EnqueueDetectionIfPlausibleAsync_WhenNoDetectionTaskExists_EnqueuesExactlyOnce()
    {
        var (chapter, _) = await CreateChapterWithFileAsync();

        bool enqueued = await _coordinator.EnqueueDetectionIfPlausibleAsync(
            chapter.Id,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<DetectSplitCandidatesTask>(t =>
                    t.ChapterId == chapter.Id
                    && t.DetectorVersion == SplitDetectionService.CURRENT_DETECTOR_VERSION
                )
            );
    }

    [Fact]
    public async Task EnqueueDetectionIfPlausibleAsync_WhenTheChapterFailedAtTheCurrentVersion_StillEnqueues()
    {
        // The upper bound of the suppression: it only ever removes the automatic retry. A user who presses
        // "detect splits" on a failed chapter must still get a run — that is the manual recovery path, and
        // it goes through this method rather than ShouldProcessAsync.
        var (chapter, chapterPath) = await CreateChapterWithFileAsync();
        var signature = ChapterFileSignature.TryCapture(chapterPath)!.Value;

        _dbContext.ChapterSplitProcessingStates.Add(
            new ChapterSplitProcessingState
            {
                ChapterId = chapter.Id,
                LastProcessedDetectorVersion = 0,
                Status = SplitProcessingStatus.Failed,
                FailedDetectorVersion = SplitDetectionService.CURRENT_DETECTOR_VERSION,
                FailureMessage = "ch1.zip is not a decodable image.",
                FailedFileLength = signature.Length,
                FailedFileLastWriteUtcTicks = signature.LastWriteUtcTicks,
                ModifiedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var enqueued = await _coordinator.EnqueueDetectionIfPlausibleAsync(
            chapter.Id,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<DetectSplitCandidatesTask>(t =>
                    t.ChapterId == chapter.Id
                    && t.DetectorVersion == SplitDetectionService.CURRENT_DETECTOR_VERSION
                )
            );
    }

    [Fact]
    public async Task EnqueueDetectionAsync_WhenTaskQueueThrows_ReleasesGateEntry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (chapter, _) = await CreateChapterWithFileAsync();
        var throwingQueue = Substitute.For<ITaskQueue>();
        throwingQueue
            .When(q => q.EnqueueAsync(Arg.Any<DetectSplitCandidatesTask>()))
            .Do(_ => throw new IOException("queue down"));
        var coordinator = new SplitProcessingCoordinator(
            _testDb.CreateFactory(),
            throwingQueue,
            _chapterChangedNotifier,
            _fileSystem,
            _logger,
            _stateManager
        );

        await Assert.ThrowsAsync<IOException>(() =>
            coordinator.EnqueueDetectionAsync(chapter.Id, cancellationToken: ct)
        );

        Assert.Equal(0, SplitProcessingCoordinator.TrackedDetectionEnqueueGateCount);
        await _coordinator.EnqueueDetectionAsync(chapter.Id, cancellationToken: ct);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<DetectSplitCandidatesTask>(t => t.ChapterId == chapter.Id));
        Assert.Equal(0, SplitProcessingCoordinator.TrackedDetectionEnqueueGateCount);
    }

    [Fact]
    public async Task EnqueueDetectionAsync_WhenCancelledWhileWaitingForGate_ReleasesWaiterEntry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (chapter, _) = await CreateChapterWithFileAsync();
        var delayQueue = new PersistingDelayTaskQueue(_dbContext, TimeSpan.FromMilliseconds(300));
        var coordinator = new SplitProcessingCoordinator(
            _testDb.CreateFactory(),
            delayQueue,
            _chapterChangedNotifier,
            _fileSystem,
            _logger,
            _stateManager
        );

        Task first = coordinator.EnqueueDetectionAsync(chapter.Id, cancellationToken: ct);
        using var waiterCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waiterCts.CancelAfter(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.EnqueueDetectionAsync(chapter.Id, cancellationToken: waiterCts.Token)
        );
        await first.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(1, delayQueue.Enqueued);
        Assert.Equal(0, SplitProcessingCoordinator.TrackedDetectionEnqueueGateCount);
    }

    [Fact]
    public async Task EnqueueDetectionAsync_ConcurrentCallsForSameChapter_EnqueueOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (chapter, _) = await CreateChapterWithFileAsync();
        var delayQueue = new PersistingDelayTaskQueue(_dbContext, TimeSpan.FromMilliseconds(150));
        var coordinator = new SplitProcessingCoordinator(
            _testDb.CreateFactory(),
            delayQueue,
            _chapterChangedNotifier,
            _fileSystem,
            _logger,
            _stateManager
        );

        await Task.WhenAll(
            coordinator.EnqueueDetectionAsync(chapter.Id, cancellationToken: ct),
            coordinator.EnqueueDetectionAsync(chapter.Id, cancellationToken: ct)
        );

        Assert.Equal(1, delayQueue.Enqueued);
        Assert.Equal(0, SplitProcessingCoordinator.TrackedDetectionEnqueueGateCount);
    }

    private sealed class PersistingDelayTaskQueue(ApplicationDbContext db, TimeSpan delay)
        : ITaskQueue
    {
        private int _enqueued;

        public int Enqueued => Volatile.Read(ref _enqueued);

        public async Task EnqueueAsync<T>(T taskData)
            where T : BaseTask
        {
            Interlocked.Increment(ref _enqueued);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay);
            }

            if (taskData is DetectSplitCandidatesTask detect)
            {
                db.PersistedTasks.Add(
                    new PersistedTask
                    {
                        Data = detect,
                        Status = PersistedTaskStatus.Pending,
                        Order = 1,
                    }
                );
                await db.SaveChangesAsync();
            }
        }

        public Task RetryAsync(PersistedTask task) => throw new NotSupportedException();

        public Task ReorderTaskAsync(PersistedTask task, int newOrder) =>
            throw new NotSupportedException();

        public Task RemoveTaskAsync(PersistedTask task) => throw new NotSupportedException();

        public Task RemoveTasksAsync(IEnumerable<PersistedTask> tasks) =>
            throw new NotSupportedException();

        // The coordinator never cancels pending tasks; report "no such row" rather than throwing so
        // a future call site cannot be bricked by this fake.
        public Task<PendingCancelOutcome> TryCancelPendingAsync(int taskId) =>
            Task.FromResult(PendingCancelOutcome.NotFound);

        // Same reasoning for running cancellation: the coordinator never touches running tasks.
        public Task<RunningCancelOutcome> TryCancelRunningAsync(int taskId) =>
            Task.FromResult(RunningCancelOutcome.NotFound);

        public Task ReplayPendingOrFailed(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IReadOnlyList<PersistedTask> GetStandardSnapshot() =>
            throw new NotSupportedException();

        public IReadOnlyList<PersistedTask> GetUpscaleSnapshot() =>
            throw new NotSupportedException();

        public Task MoveToFrontAsync(
            PersistedTask task,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ShouldProcessAsync_UsesSuppliedContextWithoutFactoryAndFreshContextOtherwise()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (chapter, _) = await CreateChapterWithFileAsync();
        var factory = _testDb.CreateFactory();
        var coordinator = new SplitProcessingCoordinator(
            factory,
            _taskQueue,
            _chapterChangedNotifier,
            _fileSystem,
            _logger,
            _stateManager
        );
        await using ApplicationDbContext supplied = _testDb.CreateContext();
        await using ApplicationDbContext observer = _testDb.CreateContext();

        await coordinator.ShouldProcessAsync(
            chapter.Id,
            StripDetectionMode.DetectOnly,
            supplied,
            ct
        );
        Assert.Equal(0, factory.CreatedCount);

        await coordinator.ShouldProcessAsync(chapter.Id, StripDetectionMode.DetectOnly, null, ct);
        Assert.True(factory.CreatedCount >= 1);
        Assert.Empty(observer.ChangeTracker.Entries());
    }
}
