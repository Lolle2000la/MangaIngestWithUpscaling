using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.MangaManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MangaManagement;

public class MangaLibraryMoverTests : IAsyncDisposable
{
    private readonly ApplicationDbContext _dbContext;
    private readonly MangaLibraryMover _libraryMover;
    private readonly IFileSystem _mockFileSystem;
    private readonly ILogger<MangaLibraryMover> _mockLogger;
    private readonly ITaskQueue _mockTaskQueue;
    private readonly string _tempDir;
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private Func<string, string, bool>? _failMove;

    public MangaLibraryMoverTests()
    {
        // Create SQLite in-memory database
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        // Create mocks. The mover now moves originals through the guarded boundary, which verifies
        // the target exists and the source is gone afterwards, so let mock calls perform real file
        // moves while still recording them for the assertions below (and route the boundary's
        // no-overwrite 3-argument overload through the recorded 2-argument call).
        _mockLogger = Substitute.For<ILogger<MangaLibraryMover>>();
        _mockTaskQueue = Substitute.For<ITaskQueue>();
        _mockFileSystem = Substitute.For<IFileSystem>();
        var realFileSystem = new GenericFileSystem();
        _mockFileSystem
            .When(x => x.CreateDirectory(Arg.Any<string>()))
            .Do(call => realFileSystem.CreateDirectory(call.ArgAt<string>(0)));
        _mockFileSystem
            .When(x => x.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(call =>
            {
                if (call.ArgAt<bool>(2))
                {
                    throw new InvalidOperationException(
                        "The guarded boundary must never move with overwrite enabled."
                    );
                }

                if (_failMove?.Invoke(call.ArgAt<string>(0), call.ArgAt<string>(1)) == true)
                {
                    throw new IOException("File in use");
                }

                _mockFileSystem.Move(call.ArgAt<string>(0), call.ArgAt<string>(1));
            });
        _mockFileSystem
            .When(x => x.Move(Arg.Any<string>(), Arg.Any<string>()))
            .Do(call =>
            {
                if (_failMove?.Invoke(call.ArgAt<string>(0), call.ArgAt<string>(1)) == true)
                {
                    throw new IOException("File in use");
                }

                realFileSystem.Move(call.ArgAt<string>(0), call.ArgAt<string>(1));
            });

        _tempDir = Path.Combine(Path.GetTempPath(), $"library_mover_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);

        _libraryMover = new MangaLibraryMover(
            _mockLogger,
            _dbContext,
            _mockTaskQueue,
            _mockFileSystem,
            TestSchedulerFactory.CreateSubstitute()
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WithSameLibrary_ShouldReturnEarly()
    {
        // Arrange
        var library = CreateTestLibrary("Source Library");
        var manga = CreateTestManga(library, "Test Manga");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await _libraryMover.MoveMangaAsync(manga, library, TestContext.Current.CancellationToken);

        // Assert
        // Verify no file operations occurred
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        _mockFileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());

        // Verify no tasks were enqueued
        await _mockTaskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WithValidMove_ShouldMoveChaptersAndUpdateDatabase()
    {
        // Arrange
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var chapter1 = CreateTestChapter(manga, "chapter1.cbz");
        var chapter2 = CreateTestChapter(manga, "chapter2.cbz");

        await _dbContext.Libraries.AddRangeAsync(sourceLibrary, targetLibrary);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddRangeAsync(chapter1, chapter2);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create test files
        var sourcePath1 = Path.Combine(sourceLibrary.NotUpscaledLibraryPath, chapter1.RelativePath);
        var sourcePath2 = Path.Combine(sourceLibrary.NotUpscaledLibraryPath, chapter2.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath2)!);
        await File.WriteAllTextAsync(
            sourcePath1,
            "chapter1 content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            sourcePath2,
            "chapter2 content",
            TestContext.Current.CancellationToken
        );

        // Act
        await _libraryMover.MoveMangaAsync(
            manga,
            targetLibrary,
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify database was updated
        Assert.Equal(targetLibrary.Id, manga.LibraryId);
        Assert.Equal(targetLibrary, manga.Library);

        // Verify target directories were created
        _mockFileSystem
            .Received(1)
            .CreateDirectory(Path.Combine(targetLibrary.NotUpscaledLibraryPath, "Test Manga"));
        _mockFileSystem
            .Received(1)
            .CreateDirectory(Path.Combine(targetLibrary.UpscaledLibraryPath!, "Test Manga"));

        // Verify files were moved
        _mockFileSystem.Received(2).Move(Arg.Any<string>(), Arg.Any<string>());

        // Verify chapter relative paths were updated
        foreach (var chapter in manga.Chapters)
        {
            Assert.StartsWith("Test Manga", chapter.RelativePath);
        }
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(manga).State);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(chapter1).State);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(chapter2).State);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WithUpscaledChapters_ShouldEnqueueRenameTasks()
    {
        // Arrange
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var upscaledChapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);
        var regularChapter = CreateTestChapter(manga, "chapter2.cbz", isUpscaled: false);

        await _dbContext.Libraries.AddRangeAsync(sourceLibrary, targetLibrary);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddRangeAsync(upscaledChapter, regularChapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create test files
        var sourcePath1 = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            upscaledChapter.RelativePath
        );
        var sourcePath2 = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            regularChapter.RelativePath
        );
        var upscaledPath = Path.Combine(
            sourceLibrary.UpscaledLibraryPath!,
            upscaledChapter.RelativePath
        );

        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath2)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);

        await File.WriteAllTextAsync(
            sourcePath1,
            "chapter1 content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            sourcePath2,
            "chapter2 content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            upscaledPath,
            "upscaled chapter1 content",
            TestContext.Current.CancellationToken
        );

        // Act
        await _libraryMover.MoveMangaAsync(
            manga,
            targetLibrary,
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify rename task was enqueued for upscaled chapter only
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<RenameUpscaledChaptersSeriesTask>(t =>
                    t.ChapterId == upscaledChapter.Id && t.NewTitle == "Test Manga"
                )
            );

        // Verify only one task was enqueued (not for regular chapter)
        await _mockTaskQueue.Received(1).EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WithMissingUpscaledFile_ShouldSkipAndLogWarning()
    {
        // Arrange
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var upscaledChapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddRangeAsync(sourceLibrary, targetLibrary);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(upscaledChapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create only the regular file, not the upscaled one
        var sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            upscaledChapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            "chapter1 content",
            TestContext.Current.CancellationToken
        );
        // Upscaled file intentionally missing

        // Act
        await _libraryMover.MoveMangaAsync(
            manga,
            targetLibrary,
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify warning was logged for missing upscaled file
        _mockLogger.ReceivedWithAnyArgs().LogWarning(default!);

        // Verify no rename task was enqueued
        await _mockTaskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WithTargetLibraryWithoutUpscaledPath_ShouldSkipUpscaledProcessing()
    {
        // Arrange
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library", hasUpscaledPath: false);
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var upscaledChapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddRangeAsync(sourceLibrary, targetLibrary);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(upscaledChapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create test files
        var sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            upscaledChapter.RelativePath
        );
        var upscaledPath = Path.Combine(
            sourceLibrary.UpscaledLibraryPath!,
            upscaledChapter.RelativePath
        );

        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);

        await File.WriteAllTextAsync(
            sourcePath,
            "chapter1 content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            upscaledPath,
            "upscaled chapter1 content",
            TestContext.Current.CancellationToken
        );

        // Act
        await _libraryMover.MoveMangaAsync(
            manga,
            targetLibrary,
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify warning was logged for missing target upscaled library path
        _mockLogger.ReceivedWithAnyArgs().LogWarning(default!);

        // Verify no rename task was enqueued
        await _mockTaskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());

        // Verify regular chapter was still moved
        _mockFileSystem.Received(1).Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WithFileOperationFailure_ShouldLogErrorAndPreserveSourceFilesAndRow()
    {
        // Arrange
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var chapter1 = CreateTestChapter(manga, "chapter1.cbz");
        var chapter2 = CreateTestChapter(manga, "chapter2.cbz");

        await _dbContext.Libraries.AddRangeAsync(sourceLibrary, targetLibrary);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddRangeAsync(chapter1, chapter2);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create test files
        var sourcePath1 = Path.Combine(sourceLibrary.NotUpscaledLibraryPath, chapter1.RelativePath);
        var sourcePath2 = Path.Combine(sourceLibrary.NotUpscaledLibraryPath, chapter2.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath2)!);
        await File.WriteAllTextAsync(
            sourcePath1,
            "chapter1 content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            sourcePath2,
            "chapter2 content",
            TestContext.Current.CancellationToken
        );
        string chapter1Relative = chapter1.RelativePath;
        string chapter2Relative = chapter2.RelativePath;

        // Fail the first guarded move.
        _failMove = (source, _) => string.Equals(source, sourcePath1, StringComparison.Ordinal);

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _libraryMover.MoveMangaAsync(
                manga,
                targetLibrary,
                TestContext.Current.CancellationToken
            )
        );

        // Assert: the failed move aborts the whole library change, leaving every source file and
        // every database row at its source location (no row aimed at a missing target).
        _mockLogger.ReceivedWithAnyArgs().LogError(default(Exception)!, default!);
        _mockFileSystem.DidNotReceive().Move(sourcePath2, Arg.Any<string>());
        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(sourceLibrary, manga.Library);
        Assert.Equal(chapter1Relative, chapter1.RelativePath);
        Assert.Equal(chapter2Relative, chapter2.RelativePath);
        Assert.Equal(
            "chapter1 content",
            await File.ReadAllTextAsync(sourcePath1, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "chapter2 content",
            await File.ReadAllTextAsync(sourcePath2, TestContext.Current.CancellationToken)
        );
        await _mockTaskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());

        _dbContext.ChangeTracker.Clear();
        Manga? reloaded = await _dbContext.MangaSeries.FirstOrDefaultAsync(
            m => m.Id == manga.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(sourceLibrary.Id, reloaded!.LibraryId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WhenTargetUpscaledRootIsUnavailable_RefusesWithoutDatabaseOrFileChanges()
    {
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        targetLibrary.UpscaledLibraryPath = Path.Combine(_tempDir, "missing_upscaled_root");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddRangeAsync(sourceLibrary, targetLibrary);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            "chapter content",
            TestContext.Current.CancellationToken
        );
        string originalRelative = chapter.RelativePath;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _libraryMover.MoveMangaAsync(
                manga,
                targetLibrary,
                TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(originalRelative, chapter.RelativePath);
        Assert.True(File.Exists(sourcePath));
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        _mockFileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        await _mockTaskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WhenSourcePathIsInternalSymlinkToAnotherChapterOriginal_RefusesAndPreservesOriginal()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        var otherChapter = CreateTestChapter(manga, "other.cbz");

        await _dbContext.Libraries.AddRangeAsync(sourceLibrary, targetLibrary);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddRangeAsync(chapter, otherChapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string otherOriginalPath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            otherChapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(otherOriginalPath)!);
        await File.WriteAllTextAsync(
            otherOriginalPath,
            "other-chapter-original",
            TestContext.Current.CancellationToken
        );

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        try
        {
            File.CreateSymbolicLink(sourcePath, otherOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string originalRelative = chapter.RelativePath;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _libraryMover.MoveMangaAsync(
                manga,
                targetLibrary,
                TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(originalRelative, chapter.RelativePath);
        Assert.Equal(
            "other-chapter-original",
            await File.ReadAllTextAsync(otherOriginalPath, TestContext.Current.CancellationToken)
        );
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        _mockFileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        await _mockTaskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WhenSourceAndTargetRootsAlias_RefusesWithoutDatabaseOrFileChanges()
    {
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        targetLibrary.NotUpscaledLibraryPath = sourceLibrary.NotUpscaledLibraryPath;
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddRangeAsync(sourceLibrary, targetLibrary);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _libraryMover.MoveMangaAsync(
                manga,
                targetLibrary,
                TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        _mockFileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        await _mockTaskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WithNullUpscaledLibraryPath_ShouldLogWarningAndSkip()
    {
        // Arrange
        var sourceLibrary = CreateTestLibrary("Source Library");
        sourceLibrary.UpscaledLibraryPath = null; // Remove upscaled path
        var targetLibrary = CreateTestLibrary("Target Library");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var upscaledChapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddRangeAsync(sourceLibrary, targetLibrary);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(upscaledChapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create test file
        var sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            upscaledChapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            "chapter1 content",
            TestContext.Current.CancellationToken
        );

        // Act
        await _libraryMover.MoveMangaAsync(
            manga,
            targetLibrary,
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify that a warning was logged (logging verification with NSubstitute can be complex due to generics)
        _mockLogger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("Upscaled library path not set for library")
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );

        // Verify no rename task was enqueued
        await _mockTaskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());

        // Verify regular file was still moved
        _mockFileSystem.Received(1).Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WhenTargetPathIsInternalSymlinkToAnotherChapterOriginal_RefusesAndPreservesFiles()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        var targetManga = CreateTestManga(targetLibrary, "Other Manga");
        var otherChapter = CreateTestChapter(targetManga, "other.cbz");
        manga.Chapters.Add(chapter);
        targetManga.Chapters.Add(otherChapter);

        await _dbContext.Libraries.AddRangeAsync([sourceLibrary, targetLibrary], ct);
        await _dbContext.MangaSeries.AddRangeAsync([manga, targetManga], ct);
        await _dbContext.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string otherOriginalPath = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            otherChapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(otherOriginalPath)!);
        await File.WriteAllTextAsync(otherOriginalPath, "other-original", ct);

        string targetPath = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Test Manga", chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        try
        {
            File.CreateSymbolicLink(targetPath, otherOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string originalRelative = chapter.RelativePath;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _libraryMover.MoveMangaAsync(manga, targetLibrary, ct)
        );

        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(originalRelative, chapter.RelativePath);
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.Equal("other-original", await File.ReadAllTextAsync(otherOriginalPath, ct));
        Assert.NotNull(new FileInfo(targetPath).LinkTarget);
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockTaskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WhenTargetFileAlreadyExists_RefusesAndPreservesBothFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);

        await _dbContext.Libraries.AddRangeAsync([sourceLibrary, targetLibrary], ct);
        await _dbContext.MangaSeries.AddAsync(manga, ct);
        await _dbContext.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "source-content", ct);
        string targetPath = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Test Manga", chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(targetPath, "existing-target-content", ct);

        string originalRelative = chapter.RelativePath;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _libraryMover.MoveMangaAsync(manga, targetLibrary, ct)
        );

        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(originalRelative, chapter.RelativePath);
        Assert.Equal("source-content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.Equal("existing-target-content", await File.ReadAllTextAsync(targetPath, ct));
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveMangaAsync_WhenSecondMoveFails_RestoresFirstMovedFileAndLeavesDatabaseUnchanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var sourceLibrary = CreateTestLibrary("Source Library");
        var targetLibrary = CreateTestLibrary("Target Library");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var chapter1 = CreateTestChapter(manga, "chapter1.cbz");
        var chapter2 = CreateTestChapter(manga, "chapter2.cbz");
        manga.Chapters.Add(chapter1);
        manga.Chapters.Add(chapter2);

        await _dbContext.Libraries.AddRangeAsync([sourceLibrary, targetLibrary], ct);
        await _dbContext.MangaSeries.AddAsync(manga, ct);
        await _dbContext.SaveChangesAsync(ct);

        string sourcePath1 = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter1.RelativePath
        );
        string sourcePath2 = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter2.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath2)!);
        await File.WriteAllTextAsync(sourcePath1, "chapter1-content", ct);
        await File.WriteAllTextAsync(sourcePath2, "chapter2-content", ct);
        string targetPath1 = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Test Manga", chapter1.FileName)
        );
        string targetPath2 = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Test Manga", chapter2.FileName)
        );

        var failingFileSystem = new FailingMoveFileSystem(new GenericFileSystem(), sourcePath2);
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            _dbContext,
            Substitute.For<ITaskQueue>(),
            failingFileSystem,
            TestSchedulerFactory.CreateSubstitute()
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mover.MoveMangaAsync(manga, targetLibrary, ct)
        );

        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(Path.Combine("Test Manga", "chapter1.cbz"), chapter1.RelativePath);
        Assert.Equal(Path.Combine("Test Manga", "chapter2.cbz"), chapter2.RelativePath);
        Assert.True(File.Exists(sourcePath1));
        Assert.Equal("chapter1-content", await File.ReadAllTextAsync(sourcePath1, ct));
        Assert.False(File.Exists(targetPath1));
        Assert.True(File.Exists(sourcePath2));
        Assert.Equal("chapter2-content", await File.ReadAllTextAsync(sourcePath2, ct));
        Assert.False(File.Exists(targetPath2));
        _dbContext.ChangeTracker.Clear();
        Manga? reloaded = await _dbContext
            .MangaSeries.Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == manga.Id, ct);
        Assert.NotNull(reloaded);
        Assert.Equal(sourceLibrary.Id, reloaded!.LibraryId);
        Assert.All(reloaded.Chapters, c => Assert.StartsWith("Test Manga", c.RelativePath));
        Assert.All(reloaded.Chapters, c =>
            Assert.Equal(EntityState.Unchanged, _dbContext.Entry(c).State)
        );
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenMutationAdvancesDuringPlanningIndexLoad_RunsOutsideGateRetriesAndMoves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Stale Source");
        Library targetLibrary = CreateTestLibrary("Stale Target");
        string?[] sourceRoots =
        [
            sourceLibrary.NotUpscaledLibraryPath,
            sourceLibrary.UpscaledLibraryPath,
        ];
        string?[] roots =
        [
            .. sourceRoots,
            targetLibrary.NotUpscaledLibraryPath,
            targetLibrary.UpscaledLibraryPath,
        ];
        bool competingBatchAcquired = false;
        int loadCount = 0;
        var interceptor = new IndexLoadCountInterceptor(() =>
        {
            if (Interlocked.Increment(ref loadCount) != 1)
            {
                return;
            }

            LibraryMutationBatch? competing = LibraryArchiveMutationGate.TryAcquireBatch(roots);
            competingBatchAcquired = competing is not null;
            competing?.Dispose();
            LibraryArchiveMutationGate.MarkLibraryMutated(sourceRoots);
        });
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(sourcePath)!, "stray.txt"),
            "stray",
            ct
        );
        string targetPath = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Test Manga", chapter.FileName)
        );
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );
        long beforeSourceNot = MutationGateTestSupport.Version(
            sourceLibrary.NotUpscaledLibraryPath
        );
        long beforeSourceUpscaled = MutationGateTestSupport.Version(
            sourceLibrary.UpscaledLibraryPath
        );

        interceptor.Enabled = true;
        await mover.MoveMangaAsync(manga, targetLibrary, ct);

        Assert.Equal(4, interceptor.Count);
        Assert.True(
            competingBatchAcquired,
            "the planning index load must run outside the exclusive library mutation gate so a concurrent gated writer is not blocked"
        );
        Assert.Equal(targetLibrary.Id, manga.LibraryId);
        Assert.Equal(Path.Combine("Test Manga", "chapter1.cbz"), chapter.RelativePath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(
            MutationGateTestSupport.Version(sourceLibrary.NotUpscaledLibraryPath) > beforeSourceNot
        );
        Assert.True(
            MutationGateTestSupport.Version(sourceLibrary.UpscaledLibraryPath)
                > beforeSourceUpscaled
        );
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Chapter stored = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(Path.Combine("Test Manga", "chapter1.cbz"), stored.RelativePath);
        Assert.Equal(
            targetLibrary.Id,
            await verify
                .MangaSeries.Where(m => m.Id == manga.Id)
                .Select(m => m.LibraryId)
                .SingleAsync(ct)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenEveryPlanningIndexLoadAdvancesMutation_FailsClosedWithoutMovesOrDirectories()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Advancing Source");
        Library targetLibrary = CreateTestLibrary("Advancing Target");
        string?[] sourceRoots =
        [
            sourceLibrary.NotUpscaledLibraryPath,
            sourceLibrary.UpscaledLibraryPath,
        ];
        string?[] roots =
        [
            .. sourceRoots,
            targetLibrary.NotUpscaledLibraryPath,
            targetLibrary.UpscaledLibraryPath,
        ];
        bool competingBatchAcquired = true;
        bool fallbackBlockedWriter = false;
        int interceptorCalls = 0;
        var interceptor = new IndexLoadCountInterceptor(() =>
        {
            int call = Interlocked.Increment(ref interceptorCalls);
            LibraryMutationBatch? competing = LibraryArchiveMutationGate.TryAcquireBatch(roots);
            if (call <= OriginalArchiveProtectionPreflight.MaxLoadAttempts * 2)
            {
                competingBatchAcquired &= competing is not null;
            }
            else
            {
                fallbackBlockedWriter = competing is null;
            }
            competing?.Dispose();
            LibraryArchiveMutationGate.MarkLibraryMutated(sourceRoots);
        });
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetSeriesDirectory = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            "Test Manga"
        );
        string targetUpscaledSeriesDirectory = Path.Combine(
            targetLibrary.UpscaledLibraryPath!,
            "Test Manga"
        );
        var moveLogger = Substitute.For<ILogger<MangaLibraryMover>>();
        var mover = new MangaLibraryMover(
            moveLogger,
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );
        long beforeSourceNot = MutationGateTestSupport.Version(
            sourceLibrary.NotUpscaledLibraryPath
        );
        long beforeSourceUpscaled = MutationGateTestSupport.Version(
            sourceLibrary.UpscaledLibraryPath
        );
        long beforeTargetNot = MutationGateTestSupport.Version(
            targetLibrary.NotUpscaledLibraryPath
        );
        long beforeTargetUpscaled = MutationGateTestSupport.Version(
            targetLibrary.UpscaledLibraryPath
        );

        interceptor.Enabled = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mover.MoveMangaAsync(manga, targetLibrary, ct)
        );

        Assert.Equal(
            (OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1) * 2,
            interceptor.Count
        );
        Assert.True(
            competingBatchAcquired,
            "every optimistic planning index load retry must run outside the exclusive library mutation gate so a concurrent gated writer is not blocked"
        );
        Assert.True(
            fallbackBlockedWriter,
            "the shared read-lease fallback must block gated writers while reloading the indexes"
        );
        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(Path.Combine("Test Manga", "chapter1.cbz"), chapter.RelativePath);
        Assert.True(File.Exists(sourcePath));
        Assert.False(Directory.Exists(targetSeriesDirectory));
        Assert.False(Directory.Exists(targetUpscaledSeriesDirectory));
        Assert.Equal(
            beforeSourceNot + (OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1) * 2,
            MutationGateTestSupport.Version(sourceLibrary.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeSourceUpscaled + (OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1) * 2,
            MutationGateTestSupport.Version(sourceLibrary.UpscaledLibraryPath)
        );
        Assert.Equal(
            beforeTargetNot,
            MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeTargetUpscaled,
            MutationGateTestSupport.Version(targetLibrary.UpscaledLibraryPath)
        );
        moveLogger
            .Received()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains(LibraryMutationStamp.StaleLibraryMutationReason)
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenTargetFileAppearsDuringFirstPreflightEvaluate_RetriesAndReProbesBeforeMoving()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Probe Source");
        Library targetLibrary = CreateTestLibrary("Probe Target");
        string?[] sourceRoots =
        [
            sourceLibrary.NotUpscaledLibraryPath,
            sourceLibrary.UpscaledLibraryPath,
        ];
        var interceptor = new IndexLoadCountInterceptor();
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetPath = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Test Manga", chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

        // The first attempt's target probe reports absent and, as a concurrent writer would,
        // publishes the target file plus a mutation version while that attempt is evaluating.
        // Only the retried attempt's probe observes the file and refuses before any move.
        var fileSystem = Substitute.For<IFileSystem>();
        int probeToggles = 0;
        fileSystem
            .FileExists(targetPath)
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref probeToggles) == 1)
                {
                    File.WriteAllText(targetPath, "blocking-target");
                    LibraryArchiveMutationGate.MarkLibraryMutated(sourceRoots);
                }

                return false;
            });
        var moveLogger = Substitute.For<ILogger<MangaLibraryMover>>();
        var taskQueue = Substitute.For<ITaskQueue>();
        var mover = new MangaLibraryMover(
            moveLogger,
            db,
            taskQueue,
            fileSystem,
            TestSchedulerFactory.CreateSubstitute()
        );

        interceptor.Enabled = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mover.MoveMangaAsync(manga, targetLibrary, ct)
        );

        Assert.Equal(4, interceptor.Count);
        Assert.Equal(1, probeToggles);
        Assert.True(File.Exists(sourcePath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("blocking-target", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(Path.Combine("Test Manga", "chapter1.cbz"), chapter.RelativePath);
        fileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        fileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
        moveLogger
            .Received()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("the target already exists", StringComparison.Ordinal)
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenTargetFileIsRemovedDuringFirstIndexLoad_ReProbesAndMoves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Removed Probe Source");
        Library targetLibrary = CreateTestLibrary("Removed Probe Target");
        string?[] sourceRoots =
        [
            sourceLibrary.NotUpscaledLibraryPath,
            sourceLibrary.UpscaledLibraryPath,
        ];
        string targetRelative = ChapterArchivePath.Relative("Test Manga", "chapter1.cbz");
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);
        int triggered = 0;
        var interceptor = new IndexLoadCountInterceptor();
        interceptor.BeforeIndexLoad = () =>
        {
            if (Interlocked.Exchange(ref triggered, 1) != 0)
            {
                return;
            }

            if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            LibraryArchiveMutationGate.MarkLibraryMutated(sourceRoots);
        };
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(sourcePath)!, "stray.txt"),
            "stray",
            ct
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(targetPath, "stale-target-file", ct);

        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );

        interceptor.Enabled = true;
        await mover.MoveMangaAsync(manga, targetLibrary, ct);

        Assert.Equal(4, interceptor.Count);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal(targetLibrary.Id, manga.LibraryId);
        Assert.Equal(targetRelative, chapter.RelativePath);
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenTitleAndChapterPathChangeDuringFirstIndexLoad_RefreshesRowsAndMovesToNewPaths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Refresh Source");
        Library targetLibrary = CreateTestLibrary("Refresh Target");
        string?[] sourceRoots =
        [
            sourceLibrary.NotUpscaledLibraryPath,
            sourceLibrary.UpscaledLibraryPath,
        ];
        const string newTitle = "Refreshed Title";
        int mangaId = 0;
        int chapterId = 0;
        string oldSourcePath = string.Empty;
        string newSourcePath = string.Empty;
        int triggered = 0;
        var interceptor = new IndexLoadCountInterceptor();
        interceptor.BeforeIndexLoad = () =>
        {
            if (Interlocked.Exchange(ref triggered, 1) != 0)
            {
                return;
            }

            using ApplicationDbContext update = database.CreateContext();
            Manga row = update.MangaSeries.Single(m => m.Id == mangaId);
            Chapter chapterRow = update.Chapters.Single(c => c.Id == chapterId);
            Directory.CreateDirectory(Path.GetDirectoryName(newSourcePath)!);
            if (File.Exists(oldSourcePath))
            {
                File.Move(oldSourcePath, newSourcePath);
            }

            row.PrimaryTitle = newTitle;
            chapterRow.RelativePath = Path.Combine(newTitle, chapterRow.FileName);
            update.SaveChanges();
            LibraryArchiveMutationGate.MarkLibraryMutated(sourceRoots);
        };
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga manga = CreateTestManga(sourceLibrary, "Original Title");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);
        mangaId = manga.Id;
        chapterId = chapter.Id;

        oldSourcePath = Path.Combine(sourceLibrary.NotUpscaledLibraryPath, chapter.RelativePath);
        newSourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            Path.Combine(newTitle, chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(oldSourcePath)!);
        await File.WriteAllTextAsync(oldSourcePath, "chapter-content", ct);
        Directory.CreateDirectory(Path.GetDirectoryName(newSourcePath)!);
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(newSourcePath)!, "stray.txt"),
            "stray",
            ct
        );
        string expectedTargetRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        string expectedTargetPath = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            expectedTargetRelative
        );

        var moveLogger = Substitute.For<ILogger<MangaLibraryMover>>();
        var mover = new MangaLibraryMover(
            moveLogger,
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );

        interceptor.Enabled = true;
        await mover.MoveMangaAsync(manga, targetLibrary, ct);

        Assert.Equal(4, interceptor.Count);
        Assert.Equal(1, triggered);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(targetLibrary.Id, manga.LibraryId);
        Assert.Equal(expectedTargetRelative, chapter.RelativePath);
        Assert.False(File.Exists(oldSourcePath));
        Assert.False(File.Exists(newSourcePath));
        Assert.True(File.Exists(expectedTargetPath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(expectedTargetPath, ct));
        moveLogger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenTargetLibraryRootsChangeWhileWaitingForGate_RetriesWithCurrentRootsAndMoves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Stale Wait Source");
        Library targetLibrary = CreateTestLibrary("Stale Wait Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string oldTargetSeriesDirectory = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath!,
            "Test Manga"
        );
        string oldTargetUpscaledSeriesDirectory = Path.Combine(
            targetLibrary.UpscaledLibraryPath!,
            "Test Manga"
        );
        string newTargetRoot = Path.Combine(_tempDir, "Stale Wait Target Changed");
        string newTargetUpscaledRoot = Path.Combine(_tempDir, "Stale Wait Target Changed Upscaled");
        Directory.CreateDirectory(newTargetRoot);
        Directory.CreateDirectory(newTargetUpscaledRoot);

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [targetLibrary.NotUpscaledLibraryPath, targetLibrary.UpscaledLibraryPath],
            ct
        );
        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        MangaLibraryMover mover = new(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        Library trackedTarget = await db.Libraries.SingleAsync(l => l.Id == targetLibrary.Id, ct);
        Task moveTask;
        try
        {
            moveTask = Task.Run(() => mover.MoveMangaAsync(trackedManga, trackedTarget, ct), ct);
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(
                    targetLibrary.NotUpscaledLibraryPath!,
                    expectedReferences: 2,
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            await using ApplicationDbContext update = await database.CreateContextAsync(ct);
            Library row = await update.Libraries.SingleAsync(l => l.Id == targetLibrary.Id, ct);
            row.NotUpscaledLibraryPath = newTargetRoot;
            row.UpscaledLibraryPath = newTargetUpscaledRoot;
            await update.SaveChangesAsync(ct);
        }
        finally
        {
            holder.Dispose();
        }

        await moveTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        string movedPath = Path.Combine(newTargetRoot, "Test Manga", "chapter1.cbz");
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(movedPath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(movedPath, ct));
        Assert.True(Directory.Exists(Path.Combine(newTargetRoot, "Test Manga")));
        Assert.True(Directory.Exists(Path.Combine(newTargetUpscaledRoot, "Test Manga")));
        Assert.False(Directory.Exists(oldTargetSeriesDirectory));
        Assert.False(Directory.Exists(oldTargetUpscaledSeriesDirectory));
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Chapter stored = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(
            targetLibrary.Id,
            await verify
                .MangaSeries.Where(m => m.Id == manga.Id)
                .Select(m => m.LibraryId)
                .SingleAsync(ct)
        );
        Assert.Equal(Path.Combine("Test Manga", "chapter1.cbz"), stored.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenTargetNotUpscaledRootBecomesSourceRootDuringPreflight_RefusesRootAliasWithoutChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Root Alias Source");
        Library targetLibrary = CreateTestLibrary("Root Alias Target");
        string?[] originalTargetRoots =
        [
            targetLibrary.NotUpscaledLibraryPath,
            targetLibrary.UpscaledLibraryPath,
        ];
        int triggered = 0;
        var interceptor = new IndexLoadCountInterceptor();
        interceptor.BeforeIndexLoad = () =>
        {
            if (Interlocked.Exchange(ref triggered, 1) != 0)
            {
                return;
            }

            using ApplicationDbContext update = database.CreateContext();
            Library row = update.Libraries.Single(l => l.Id == targetLibrary.Id);
            row.NotUpscaledLibraryPath = sourceLibrary.NotUpscaledLibraryPath;
            update.SaveChanges();
            LibraryArchiveMutationGate.MarkLibraryMutated(originalTargetRoots);
        };
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        chapter.RelativePath = Path.Combine("Legacy Folder", chapter.FileName);
        manga.Chapters.Add(chapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string relativeBefore = chapter.RelativePath;
        string targetSeriesDirectory = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            "Test Manga"
        );
        string aliasTargetSeriesDirectory = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            "Test Manga"
        );
        string targetUpscaledSeriesDirectory = Path.Combine(
            targetLibrary.UpscaledLibraryPath!,
            "Test Manga"
        );
        var moveLogger = Substitute.For<ILogger<MangaLibraryMover>>();
        var taskQueue = Substitute.For<ITaskQueue>();
        var fileSystem = Substitute.For<IFileSystem>();
        var mover = new MangaLibraryMover(
            moveLogger,
            db,
            taskQueue,
            fileSystem,
            TestSchedulerFactory.CreateSubstitute()
        );

        interceptor.Enabled = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mover.MoveMangaAsync(manga, targetLibrary, ct)
        );

        Assert.Equal(1, triggered);
        Assert.True(File.Exists(sourcePath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.False(Directory.Exists(targetSeriesDirectory));
        Assert.False(Directory.Exists(aliasTargetSeriesDirectory));
        Assert.False(Directory.Exists(targetUpscaledSeriesDirectory));
        fileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        fileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>());
        fileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(relativeBefore, chapter.RelativePath);
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga stored = await verify.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
        Chapter storedChapter = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(sourceLibrary.Id, stored.LibraryId);
        Assert.Equal(relativeBefore, storedChapter.RelativePath);
        moveLogger
            .Received()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!
                        .Contains(
                            "the source and target not-upscaled roots are the same, aliased or unavailable",
                            StringComparison.Ordinal
                        )
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenTargetUpscaledRootBecomesItsNotUpscaledRootDuringPreflight_RefusesWithoutChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Root Self Alias Source");
        Library targetLibrary = CreateTestLibrary("Root Self Alias Target");
        string?[] originalTargetRoots =
        [
            targetLibrary.NotUpscaledLibraryPath,
            targetLibrary.UpscaledLibraryPath,
        ];
        string originalTargetUpscaledRoot = targetLibrary.UpscaledLibraryPath!;
        int triggered = 0;
        var interceptor = new IndexLoadCountInterceptor();
        interceptor.BeforeIndexLoad = () =>
        {
            if (Interlocked.Exchange(ref triggered, 1) != 0)
            {
                return;
            }

            using ApplicationDbContext update = database.CreateContext();
            Library row = update.Libraries.Single(l => l.Id == targetLibrary.Id);
            row.UpscaledLibraryPath = row.NotUpscaledLibraryPath;
            update.SaveChanges();
            LibraryArchiveMutationGate.MarkLibraryMutated(originalTargetRoots);
        };
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string relativeBefore = chapter.RelativePath;
        string targetSeriesDirectory = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            "Test Manga"
        );
        string oldTargetUpscaledSeriesDirectory = Path.Combine(
            originalTargetUpscaledRoot,
            "Test Manga"
        );
        var moveLogger = Substitute.For<ILogger<MangaLibraryMover>>();
        var taskQueue = Substitute.For<ITaskQueue>();
        var fileSystem = Substitute.For<IFileSystem>();
        var mover = new MangaLibraryMover(
            moveLogger,
            db,
            taskQueue,
            fileSystem,
            TestSchedulerFactory.CreateSubstitute()
        );

        interceptor.Enabled = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mover.MoveMangaAsync(manga, targetLibrary, ct)
        );

        Assert.Equal(1, triggered);
        Assert.True(File.Exists(sourcePath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.False(Directory.Exists(targetSeriesDirectory));
        Assert.False(Directory.Exists(oldTargetUpscaledSeriesDirectory));
        fileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        fileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>());
        fileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(relativeBefore, chapter.RelativePath);
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga stored = await verify.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
        Chapter storedChapter = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(sourceLibrary.Id, stored.LibraryId);
        Assert.Equal(relativeBefore, storedChapter.RelativePath);
        moveLogger
            .Received()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("target library", StringComparison.Ordinal)
                    && o.ToString()!
                        .Contains(
                            "has equal, aliased or unavailable roots",
                            StringComparison.Ordinal
                        )
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(originalTargetUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenSourceUpscaledRootBecomesItsNotUpscaledRootDuringPreflight_RefusesWithoutChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Source Self Alias Source");
        Library targetLibrary = CreateTestLibrary("Source Self Alias Target");
        string?[] originalSourceRoots =
        [
            sourceLibrary.NotUpscaledLibraryPath,
            sourceLibrary.UpscaledLibraryPath,
        ];
        string originalSourceUpscaledRoot = sourceLibrary.UpscaledLibraryPath!;
        int triggered = 0;
        var interceptor = new IndexLoadCountInterceptor();
        interceptor.BeforeIndexLoad = () =>
        {
            if (Interlocked.Exchange(ref triggered, 1) != 0)
            {
                return;
            }

            using ApplicationDbContext update = database.CreateContext();
            Library row = update.Libraries.Single(l => l.Id == sourceLibrary.Id);
            row.UpscaledLibraryPath = row.NotUpscaledLibraryPath;
            update.SaveChanges();
            LibraryArchiveMutationGate.MarkLibraryMutated(originalSourceRoots);
        };
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string relativeBefore = chapter.RelativePath;
        string targetSeriesDirectory = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            "Test Manga"
        );
        string oldSourceUpscaledSeriesDirectory = Path.Combine(
            originalSourceUpscaledRoot,
            "Test Manga"
        );
        var moveLogger = Substitute.For<ILogger<MangaLibraryMover>>();
        var taskQueue = Substitute.For<ITaskQueue>();
        var fileSystem = Substitute.For<IFileSystem>();
        var mover = new MangaLibraryMover(
            moveLogger,
            db,
            taskQueue,
            fileSystem,
            TestSchedulerFactory.CreateSubstitute()
        );

        interceptor.Enabled = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mover.MoveMangaAsync(manga, targetLibrary, ct)
        );

        Assert.Equal(1, triggered);
        Assert.True(File.Exists(sourcePath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.False(Directory.Exists(targetSeriesDirectory));
        Assert.False(Directory.Exists(oldSourceUpscaledSeriesDirectory));
        fileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        fileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>());
        fileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>());
        Assert.Equal(sourceLibrary.Id, manga.LibraryId);
        Assert.Equal(relativeBefore, chapter.RelativePath);
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga stored = await verify.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
        Chapter storedChapter = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(sourceLibrary.Id, stored.LibraryId);
        Assert.Equal(relativeBefore, storedChapter.RelativePath);
        moveLogger
            .Received()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("source library", StringComparison.Ordinal)
                    && o.ToString()!
                        .Contains(
                            "has equal, aliased or unavailable roots",
                            StringComparison.Ordinal
                        )
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(originalSourceUpscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhileTargetLibraryGateIsHeld_WaitsBeforeCreatingDirectoriesAndPublishesVersions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var sourceLibrary = CreateTestLibrary("Wait Source");
        var targetLibrary = CreateTestLibrary("Wait Target");
        var manga = CreateTestManga(sourceLibrary, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);

        await _dbContext.Libraries.AddRangeAsync([sourceLibrary, targetLibrary], ct);
        await _dbContext.MangaSeries.AddAsync(manga, ct);
        await _dbContext.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetPath = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Test Manga", chapter.FileName)
        );
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        string targetUpscaledDirectory = Path.Combine(
            targetLibrary.UpscaledLibraryPath!,
            "Test Manga"
        );
        string?[] sourceRoots =
        [
            sourceLibrary.NotUpscaledLibraryPath,
            sourceLibrary.UpscaledLibraryPath,
        ];
        string?[] targetRoots =
        [
            targetLibrary.NotUpscaledLibraryPath,
            targetLibrary.UpscaledLibraryPath,
        ];
        long beforeSource = MutationGateTestSupport.Version(sourceLibrary.NotUpscaledLibraryPath);
        long beforeTarget = MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath);

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(
            targetRoots,
            ct
        );
        Task moveTask;
        try
        {
            moveTask = Task.Run(() => _libraryMover.MoveMangaAsync(manga, targetLibrary, ct), ct);
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(
                    targetLibrary.NotUpscaledLibraryPath!,
                    expectedReferences: 2,
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(moveTask.IsCompleted);
            Assert.True(File.Exists(sourcePath));
            Assert.False(File.Exists(targetPath));
            Assert.False(Directory.Exists(targetDirectory));
            Assert.False(Directory.Exists(targetUpscaledDirectory));
            Assert.Equal(
                beforeSource,
                MutationGateTestSupport.Version(sourceLibrary.NotUpscaledLibraryPath)
            );
            Assert.Equal(
                beforeTarget,
                MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath)
            );
        }
        finally
        {
            holder.Dispose();
        }

        await moveTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(Directory.Exists(targetDirectory));
        Assert.True(Directory.Exists(targetUpscaledDirectory));
        Assert.Equal(targetLibrary.Id, manga.LibraryId);
        Assert.True(
            MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath) > beforeTarget
        );
        Assert.True(
            MutationGateTestSupport.Version(sourceLibrary.NotUpscaledLibraryPath) > beforeSource
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.All(sourceRoots, root => Assert.False(LibraryArchiveMutationGate.IsTracked(root)));
        Assert.All(targetRoots, root => Assert.False(LibraryArchiveMutationGate.IsTracked(root)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhileLoaderLoadsAfterDatabaseCommit_InvalidatesCapturedSnapshotAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Gap Source");
        Library targetLibrary = CreateTestLibrary("Gap Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetRelative = ChapterArchivePath.Relative("Test Manga", chapter.FileName);
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);

        var observer = new LibrarySaveGapObserver(database, () => targetLibrary);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            observer
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedTarget = await db.Libraries.FirstAsync(l => l.Id == targetLibrary.Id, ct);
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );
        long beforeTarget = MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath);
        long beforeSource = MutationGateTestSupport.Version(sourceLibrary.NotUpscaledLibraryPath);

        await mover.MoveMangaAsync(trackedManga, trackedTarget, ct);

        OriginalArchiveIndex gapSnapshot = Assert.Single(observer.Snapshots);
        Assert.Contains(gapSnapshot.Entries, entry =>
            entry.ChapterId == trackedManga.Chapters.Single().Id
            && PathsEqual(entry.Path, targetPath)
        );
        GraphVersionAssertions.AssertSnapshotStale(gapSnapshot, targetPath);
        Assert.True(
            MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath) > beforeTarget
        );
        Assert.True(
            MutationGateTestSupport.Version(sourceLibrary.NotUpscaledLibraryPath) > beforeSource
        );
        await GraphVersionAssertions.AssertFreshIndexConsistentAsync(
            database,
            targetLibrary,
            fresh =>
                fresh.Entries.Any(entry =>
                    entry.ChapterId == trackedManga.Chapters.Single().Id
                    && PathsEqual(entry.Path, targetPath)
                ),
            ct
        );
        Assert.Equal(targetRelative, trackedManga.Chapters.Single().RelativePath);
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WithFlatChapterRelativePath_PreservesSourceLibraryRoot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library sourceLibrary = CreateTestLibrary("Flat Source");
        Library targetLibrary = CreateTestLibrary("Flat Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        chapter.RelativePath = "chapter1.cbz";
        manga.Chapters.Add(chapter);

        await _dbContext.Libraries.AddRangeAsync([sourceLibrary, targetLibrary], ct);
        await _dbContext.MangaSeries.AddAsync(manga, ct);
        await _dbContext.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(sourceLibrary.NotUpscaledLibraryPath, "chapter1.cbz");
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);

        await _libraryMover.MoveMangaAsync(manga, targetLibrary, ct);

        Assert.False(File.Exists(sourcePath));
        Assert.True(Directory.Exists(sourceLibrary.NotUpscaledLibraryPath));
        Assert.True(Directory.Exists(sourceLibrary.UpscaledLibraryPath));
        Assert.True(Directory.Exists(targetLibrary.NotUpscaledLibraryPath));
        Assert.Equal(targetLibrary.Id, manga.LibraryId);
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WithMultipleChapters_LoadsEachLibraryIndexOncePerOperation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Count Source");
        Library targetLibrary = CreateTestLibrary("Count Target");
        IndexLoadCountInterceptor interceptor = new();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);

        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter[] chapters =
        [
            CreateTestChapter(manga, "chapter1.cbz"),
            CreateTestChapter(manga, "chapter2.cbz"),
            CreateTestChapter(manga, "chapter3.cbz"),
        ];
        manga.Chapters.AddRange(chapters);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        // Pre-create the target series directories so the directory-ensure step needs no fresh
        // index load, and leave a stray file in the source series directory so the post-move
        // empty-directory cleanup needs no fresh index load either: every counted load then
        // comes from the two preflight loads and nothing else.
        Directory.CreateDirectory(
            Path.Combine(targetLibrary.NotUpscaledLibraryPath!, "Test Manga")
        );
        Directory.CreateDirectory(Path.Combine(targetLibrary.UpscaledLibraryPath!, "Test Manga"));
        string sourceSeriesDirectory = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath!,
            "Test Manga"
        );
        Directory.CreateDirectory(sourceSeriesDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(sourceSeriesDirectory, "unrelated.txt"),
            "stray",
            ct
        );
        foreach (Chapter chapter in chapters)
        {
            string sourcePath = Path.Combine(
                sourceLibrary.NotUpscaledLibraryPath!,
                chapter.RelativePath
            );
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            await File.WriteAllTextAsync(sourcePath, $"{chapter.FileName} content", ct);
        }

        MangaLibraryMover mover = new(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await mover.MoveMangaAsync(manga, targetLibrary, ct);

        // One full index load per library for the whole operation — the two preflight loads —
        // independent of the chapter count: the per-chapter boundary moves reuse the settled
        // workspace snapshots instead of rebuilding either library index per chapter. The
        // pre-workspace code loaded both indexes once per chapter (2 + 2*3 = 8 here).
        Assert.Equal(2, interceptor.Count);

        // The move itself completed: rows reparented, paths rewritten, files relocated.
        Assert.Equal(targetLibrary.Id, manga.LibraryId);
        foreach (Chapter chapter in chapters)
        {
            Assert.Equal(Path.Combine("Test Manga", chapter.FileName), chapter.RelativePath);
            Assert.True(
                File.Exists(
                    Path.Combine(targetLibrary.NotUpscaledLibraryPath!, chapter.RelativePath)
                ),
                $"expected {chapter.FileName} at the target path"
            );
            Assert.False(
                File.Exists(
                    Path.Combine(sourceLibrary.NotUpscaledLibraryPath!, chapter.RelativePath)
                ),
                $"expected {chapter.FileName} to be gone from the source path"
            );
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReloadTargetOriginalsWithMovedEntriesAsync_FoldsMovedEntriesWithPerChapterDeltas()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library sourceLibrary = CreateTestLibrary("Fold Source");
        Library targetLibrary = CreateTestLibrary("Fold Target");
        Manga sourceManga = CreateTestManga(sourceLibrary, "Source Manga");
        Chapter sourceChapter = CreateTestChapter(sourceManga, "chapter1.cbz");
        sourceManga.Chapters.Add(sourceChapter);
        Manga targetManga = CreateTestManga(targetLibrary, "Target Manga");
        Chapter targetChapter = CreateTestChapter(targetManga, "target-chapter.cbz");
        targetManga.Chapters.Add(targetChapter);

        await _dbContext.Libraries.AddRangeAsync([sourceLibrary, targetLibrary], ct);
        await _dbContext.MangaSeries.AddRangeAsync([sourceManga, targetManga], ct);
        await _dbContext.SaveChangesAsync(ct);

        // The committed move already put the chapter's file at its target path; the database
        // rows still point at the source library until the final save, so the reload must fold
        // the moved entry in for the boundary to see it.
        string targetPath = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath!,
            ChapterArchivePath.Relative("Source Manga", sourceChapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(targetPath, "moved-content", ct);

        OriginalArchiveIndex freshTarget = await OriginalArchiveIndex.LoadForLibraryAsync(
            _dbContext,
            targetLibrary,
            ct
        );
        Assert.True(freshTarget.IsComplete, freshTarget.FailureReason);
        Assert.DoesNotContain(freshTarget.Entries, entry => entry.ChapterId == sourceChapter.Id);

        OriginalArchiveIndex folded =
            await _libraryMover.ReloadTargetOriginalsWithMovedEntriesAsync(
                targetLibrary,
                [new OriginalArchiveEntry(sourceChapter.Id, targetPath)],
                ct
            );

        Assert.True(folded.IsComplete, folded.FailureReason);
        Assert.False(folded.IsStale);
        Assert.Null(folded.GetMutationStaleReason());
        // The fold appends exactly the moved entry after the reloaded target entries and
        // resolves only the moved path (the delta's per-call resolution count); the kept
        // entries reuse the reloaded snapshot's resolved data.
        Assert.Equal(freshTarget.Entries.Count + 1, folded.Entries.Count);
        Assert.Equal(new OriginalArchiveEntry(sourceChapter.Id, targetPath), folded.Entries[^1]);
        Assert.Equal(1, folded.ResolvedEntryPathCallCount);
        Assert.Equal(freshTarget.LibraryMutationVersions, folded.LibraryMutationVersions);

        // The fold's purpose: the moved target becomes visible exactly like the committed
        // filesystem truth, while the plain reload does not know about it.
        OriginalAliasResult movedMatch = folded.FindSameOrAliasPath(
            targetPath,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, movedMatch.Status);
        Assert.Equal(sourceChapter.Id, movedMatch.MatchedEntry!.ChapterId);
        Assert.Equal(
            OriginalAliasStatus.NoMatch,
            freshTarget.FindSameOrAliasPath(targetPath, excludedChapterId: null).Status
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReloadTargetOriginalsWithMovedEntriesAsync_WhenNothingMoved_ReturnsReloadUnchanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library targetLibrary = CreateTestLibrary("FoldEmpty Target");
        Manga targetManga = CreateTestManga(targetLibrary, "Target Manga");
        Chapter targetChapter = CreateTestChapter(targetManga, "target-chapter.cbz");
        targetManga.Chapters.Add(targetChapter);
        await _dbContext.Libraries.AddAsync(targetLibrary, ct);
        await _dbContext.MangaSeries.AddAsync(targetManga, ct);
        await _dbContext.SaveChangesAsync(ct);

        OriginalArchiveIndex freshTarget = await OriginalArchiveIndex.LoadForLibraryAsync(
            _dbContext,
            targetLibrary,
            ct
        );
        OriginalArchiveIndex result =
            await _libraryMover.ReloadTargetOriginalsWithMovedEntriesAsync(targetLibrary, [], ct);

        // No moved entries: the reload is returned unchanged, without any fold or invalidation.
        Assert.True(result.IsComplete, result.FailureReason);
        Assert.False(result.IsStale);
        Assert.Equal(freshTarget.Entries, result.Entries);
        Assert.Equal(freshTarget.ResolvedEntryPathCallCount, result.ResolvedEntryPathCallCount);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReloadTargetOriginalsWithMovedEntriesAsync_WhenMovedPathUnresolvable_FailsClosedWithInvalidatedSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library targetLibrary = CreateTestLibrary("FoldBroken Target");
        Manga targetManga = CreateTestManga(targetLibrary, "Target Manga");
        Chapter targetChapter = CreateTestChapter(targetManga, "target-chapter.cbz");
        targetManga.Chapters.Add(targetChapter);
        await _dbContext.Libraries.AddAsync(targetLibrary, ct);
        await _dbContext.MangaSeries.AddAsync(targetManga, ct);
        await _dbContext.SaveChangesAsync(ct);

        string brokenLink = Path.Combine(targetLibrary.NotUpscaledLibraryPath!, "broken-link.cbz");
        string missingTarget = Path.Combine(
            targetLibrary.NotUpscaledLibraryPath!,
            "missing-target.cbz"
        );
        try
        {
            File.CreateSymbolicLink(brokenLink, missingTarget);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        try
        {
            // A moved path that can no longer be resolved makes the delta fold refuse. The
            // production loader must fail closed: the returned snapshot is invalidated so the
            // workspace/boundary validation refuses instead of guarding without the moved entry.
            OriginalArchiveIndex result =
                await _libraryMover.ReloadTargetOriginalsWithMovedEntriesAsync(
                    targetLibrary,
                    [new OriginalArchiveEntry(targetChapter.Id, brokenLink)],
                    ct
                );

            Assert.True(result.IsStale);
            Assert.NotNull(result.GetMutationStaleReason());
        }
        finally
        {
            // File.Delete removes the symlink itself even though its target is missing.
            File.Delete(brokenLink);
        }
    }

    [Theory]
    [InlineData("chapter-rename")]
    [InlineData("title")]
    [InlineData("root")]
    [InlineData("library-delete")]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenFreshRowChangesBetweenMovesAndSave_RollsBackFilesAndThrows(
        string mutation
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Commit Guard Source");
        Library targetLibrary = CreateTestLibrary("Commit Guard Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetRelative = ChapterArchivePath.Relative("Test Manga", chapter.FileName);
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedTarget = await db.Libraries.FirstAsync(l => l.Id == targetLibrary.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );
        long versionAtSeam = -1;
        mover.BeforeDatabaseMutationForTests = async token =>
        {
            versionAtSeam = MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath);
            await using ApplicationDbContext update = await database.CreateContextAsync(token);
            switch (mutation)
            {
                case "chapter-rename":
                    Chapter chapterRow = await update.Chapters.SingleAsync(
                        c => c.Id == chapter.Id,
                        token
                    );
                    chapterRow.RelativePath = Path.Combine("Test Manga", "renamed.cbz");
                    break;
                case "title":
                    Manga mangaRow = await update.MangaSeries.SingleAsync(
                        m => m.Id == manga.Id,
                        token
                    );
                    mangaRow.PrimaryTitle = "Renamed Title";
                    break;
                case "root":
                    string newRoot = Path.Combine(_tempDir, "renamed-target-root");
                    Directory.CreateDirectory(newRoot);
                    Library targetRow = await update.Libraries.SingleAsync(
                        l => l.Id == targetLibrary.Id,
                        token
                    );
                    targetRow.NotUpscaledLibraryPath = newRoot;
                    break;
                case "library-delete":
                    Library deletedTarget = await update.Libraries.SingleAsync(
                        l => l.Id == targetLibrary.Id,
                        token
                    );
                    update.Libraries.Remove(deletedTarget);
                    break;
                default:
                    throw new InvalidOperationException($"unknown mutation {mutation}");
            }

            await update.SaveChangesAsync(token);
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mover.MoveMangaAsync(trackedManga, trackedTarget, ct)
        );

        Assert.True(File.Exists(sourcePath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(
            versionAtSeam + 1,
            MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath)
        );
        Assert.Equal(sourceLibrary.Id, trackedManga.LibraryId);
        Assert.Equal(sourceLibrary.Id, trackedManga.Library.Id);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.False(db.ChangeTracker.HasChanges());
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga storedManga = await verify
            .MangaSeries.Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal(sourceLibrary.Id, storedManga.LibraryId);
        Chapter storedChapter = storedManga.Chapters.Single(c => c.Id == chapter.Id);
        string expectedStoredRelative =
            mutation == "chapter-rename"
                ? Path.Combine("Test Manga", "renamed.cbz")
                : chapter.RelativePath;
        Assert.Equal(expectedStoredRelative, storedChapter.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenPostCommitSaveChangesFails_KeepsCommittedMoveAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Post Commit Source");
        Library targetLibrary = CreateTestLibrary("Post Commit Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetRelative = ChapterArchivePath.Relative("Test Manga", chapter.FileName);
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);
        // Pre-create the target series directories and leave a stray file in the source series
        // directory so no directory creation or cleanup publication lands around the commit.
        Directory.CreateDirectory(Path.Combine(targetLibrary.NotUpscaledLibraryPath, "Test Manga"));
        Directory.CreateDirectory(Path.Combine(targetLibrary.UpscaledLibraryPath!, "Test Manga"));
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(sourcePath)!, "stray.txt"),
            "stray",
            ct
        );

        var saveInterceptor = new FailingSaveChangesInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            saveInterceptor
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedTarget = await db.Libraries.FirstAsync(l => l.Id == targetLibrary.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );
        long versionAtInterceptorFailure = -1;
        saveInterceptor.OnSavingChanges = () =>
        {
            versionAtInterceptorFailure = MutationGateTestSupport.Version(
                targetLibrary.NotUpscaledLibraryPath
            );
        };

        await mover.MoveMangaAsync(trackedManga, trackedTarget, ct);

        Assert.True(saveInterceptor.Attempts > 0, "the post-commit SaveChanges must be attempted");
        Assert.True(versionAtInterceptorFailure >= 0);
        Assert.Equal(
            versionAtInterceptorFailure + 1,
            MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath)
        );
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal(targetLibrary.Id, trackedManga.LibraryId);
        Assert.Equal(trackedTarget, trackedManga.Library);
        Assert.Equal(targetRelative, trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.False(db.ChangeTracker.HasChanges());
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga storedManga = await verify
            .MangaSeries.Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal(targetLibrary.Id, storedManga.LibraryId);
        Assert.Equal(
            targetRelative,
            storedManga.Chapters.Single(c => c.Id == chapter.Id).RelativePath
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WhenPreCommitDatabaseSaveFails_RollsBackFilesAndKeepsDatabaseUnchanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Pre Commit Source");
        Library targetLibrary = CreateTestLibrary("Pre Commit Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetRelative = ChapterArchivePath.Relative("Test Manga", chapter.FileName);
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);
        // Pre-create the target series directories so the only versions published are the file
        // move and its rollback restore.
        Directory.CreateDirectory(Path.Combine(targetLibrary.NotUpscaledLibraryPath, "Test Manga"));
        Directory.CreateDirectory(Path.Combine(targetLibrary.UpscaledLibraryPath!, "Test Manga"));

        var writeFailureInterceptor = new FailingUpdateCommandInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            writeFailureInterceptor
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedTarget = await db.Libraries.FirstAsync(l => l.Id == targetLibrary.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );
        long versionBefore = MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath);

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mover.MoveMangaAsync(trackedManga, trackedTarget, ct)
        );

        Assert.True(
            writeFailureInterceptor.UpdateAttempts > 0,
            "the write interceptor must have observed the database update attempt"
        );
        Assert.Contains(
            "injected library move database failure",
            thrown.ToString(),
            StringComparison.Ordinal
        );
        Assert.True(File.Exists(sourcePath));
        Assert.Equal("chapter-content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        // Move publication + restore publication, but nothing from the failed save batch.
        Assert.Equal(
            versionBefore + 2,
            MutationGateTestSupport.Version(targetLibrary.NotUpscaledLibraryPath)
        );
        Assert.Equal(sourceLibrary.Id, trackedManga.LibraryId);
        Assert.Equal(sourceLibrary.Id, trackedManga.Library.Id);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.False(db.ChangeTracker.HasChanges());
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga storedManga = await verify
            .MangaSeries.Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal(sourceLibrary.Id, storedManga.LibraryId);
        Assert.Equal(
            chapter.RelativePath,
            storedManga.Chapters.Single(c => c.Id == chapter.Id).RelativePath
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WithUnrelatedPendingTrackedEdit_DoesNotFlushItAndCleansMovedEntries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Pending Edit Source");
        Library targetLibrary = CreateTestLibrary("Pending Edit Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Manga unrelatedManga = CreateTestManga(sourceLibrary, "Unrelated Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.AddRange(manga, unrelatedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetRelative = ChapterArchivePath.Relative("Test Manga", chapter.FileName);
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Manga trackedUnrelated = await db.MangaSeries.FirstAsync(
            m => m.Id == unrelatedManga.Id,
            ct
        );
        Library trackedTarget = await db.Libraries.FirstAsync(l => l.Id == targetLibrary.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        trackedUnrelated.Author = "Pending Author";
        Assert.True(db.ChangeTracker.HasChanges());
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await mover.MoveMangaAsync(trackedManga, trackedTarget, ct);

        Assert.Equal(EntityState.Modified, db.Entry(trackedUnrelated).State);
        Assert.Equal("Pending Author", trackedUnrelated.Author);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.Equal(targetLibrary.Id, trackedManga.LibraryId);
        Assert.Equal(trackedTarget, trackedManga.Library);
        Assert.Equal(targetRelative, trackedChapter.RelativePath);
        Assert.True(File.Exists(targetPath));
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga storedUnrelated = await verify.MangaSeries.SingleAsync(
            m => m.Id == unrelatedManga.Id,
            ct
        );
        Assert.Null(storedUnrelated.Author);
        Manga storedManga = await verify
            .MangaSeries.Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal(targetLibrary.Id, storedManga.LibraryId);
        Assert.Equal(
            targetRelative,
            storedManga.Chapters.Single(c => c.Id == chapter.Id).RelativePath
        );
        Assert.False(File.Exists(sourcePath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WithPendingEditOnMovedEntities_PreservesEditAndUpdatesMoveFieldsCleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Pending Same Source");
        Library targetLibrary = CreateTestLibrary("Pending Same Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetRelative = ChapterArchivePath.Relative("Test Manga", chapter.FileName);
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedTarget = await db.Libraries.FirstAsync(l => l.Id == targetLibrary.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );
        // Apply pending edits on the moved entities after the preflight reload (which refreshes
        // tracked scalars) and before the database save, so the post-commit mapping is what must
        // preserve them.
        mover.BeforeDatabaseMutationForTests = _ =>
        {
            trackedManga.Author = "Pending Same Author";
            trackedChapter.CreatedAt = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
            Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
            return Task.CompletedTask;
        };

        await mover.MoveMangaAsync(trackedManga, trackedTarget, ct);

        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
        Assert.Equal("Pending Same Author", trackedManga.Author);
        Assert.Equal(targetLibrary.Id, trackedManga.LibraryId);
        Assert.Equal(trackedTarget, trackedManga.Library);
        Assert.False(db.Entry(trackedManga).Property(m => m.LibraryId).IsModified);
        Assert.False(db.Entry(trackedManga).Property(m => m.ModifiedAt).IsModified);
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        Assert.Equal(new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), trackedChapter.CreatedAt);
        Assert.Equal(targetRelative, trackedChapter.RelativePath);
        Assert.False(db.Entry(trackedChapter).Property(c => c.RelativePath).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.ModifiedAt).IsModified);
        Assert.True(File.Exists(targetPath));
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga storedManga = await verify
            .MangaSeries.Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal(targetLibrary.Id, storedManga.LibraryId);
        Assert.Null(storedManga.Author);
        Chapter storedChapter = storedManga.Chapters.Single(c => c.Id == chapter.Id);
        Assert.Equal(targetRelative, storedChapter.RelativePath);
        Assert.NotEqual(
            new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            storedChapter.CreatedAt
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WithPendingEditsBeforePreflight_PreservesPendingStateAndMoves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Pending Before Source");
        Library targetLibrary = CreateTestLibrary("Pending Before Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetRelative = ChapterArchivePath.Relative("Test Manga", chapter.FileName);
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedTarget = await db.Libraries.FirstAsync(l => l.Id == targetLibrary.Id, ct);
        Library trackedSourceLibrary = trackedManga.Library!;
        Chapter trackedChapter = trackedManga.Chapters.Single();
        DateTime pendingCreatedAt = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        trackedManga.Author = "Pending Author Before Preflight";
        trackedChapter.CreatedAt = pendingCreatedAt;
        trackedSourceLibrary.Name = "Pending Library Name";
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        Assert.Equal(EntityState.Modified, db.Entry(trackedSourceLibrary).State);
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await mover.MoveMangaAsync(trackedManga, trackedTarget, ct);

        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
        Assert.Equal("Pending Author Before Preflight", trackedManga.Author);
        Assert.Equal(targetLibrary.Id, trackedManga.LibraryId);
        Assert.Equal(trackedTarget, trackedManga.Library);
        Assert.False(db.Entry(trackedManga).Property(m => m.LibraryId).IsModified);
        Assert.False(db.Entry(trackedManga).Property(m => m.ModifiedAt).IsModified);
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        Assert.Equal(pendingCreatedAt, trackedChapter.CreatedAt);
        Assert.Equal(targetRelative, trackedChapter.RelativePath);
        Assert.False(db.Entry(trackedChapter).Property(c => c.RelativePath).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.ModifiedAt).IsModified);
        Assert.Equal(EntityState.Modified, db.Entry(trackedSourceLibrary).State);
        Assert.Equal("Pending Library Name", trackedSourceLibrary.Name);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga storedManga = await verify
            .MangaSeries.Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal(targetLibrary.Id, storedManga.LibraryId);
        Assert.Null(storedManga.Author);
        Chapter storedChapter = storedManga.Chapters.Single(c => c.Id == chapter.Id);
        Assert.Equal(targetRelative, storedChapter.RelativePath);
        Assert.NotEqual(pendingCreatedAt, storedChapter.CreatedAt);
        Library storedSource = await verify.Libraries.SingleAsync(
            l => l.Id == sourceLibrary.Id,
            ct
        );
        Assert.Equal("Pending Before Source", storedSource.Name);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_WithPendingAddedAndDeletedChaptersBeforePreflight_PreservesStates()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Pending Added Source");
        Library targetLibrary = CreateTestLibrary("Pending Added Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetRelative = ChapterArchivePath.Relative("Test Manga", chapter.FileName);
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedTarget = await db.Libraries.FirstAsync(l => l.Id == targetLibrary.Id, ct);
        Chapter trackedDeleted = trackedManga.Chapters.Single();
        var pendingAdded = new Chapter
        {
            FileName = "pending.cbz",
            RelativePath = Path.Combine("Test Manga", "pending.cbz"),
            Manga = trackedManga,
            MangaId = trackedManga.Id,
        };
        trackedManga.Chapters.Add(pendingAdded);
        db.Entry(trackedDeleted).State = EntityState.Deleted;
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Deleted, db.Entry(trackedDeleted).State);
        Assert.Equal(EntityState.Added, db.Entry(pendingAdded).State);
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await mover.MoveMangaAsync(trackedManga, trackedTarget, ct);

        Assert.Equal(EntityState.Deleted, db.Entry(trackedDeleted).State);
        Assert.Equal(EntityState.Added, db.Entry(pendingAdded).State);
        Assert.Contains(pendingAdded, trackedManga.Chapters);
        Assert.Equal(targetLibrary.Id, trackedManga.LibraryId);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Chapter storedChapter = await verify
            .Chapters.AsNoTracking()
            .Include(c => c.Manga)
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(targetLibrary.Id, storedChapter.Manga.LibraryId);
        Assert.Equal(targetRelative, storedChapter.RelativePath);
        Assert.False(
            await verify.Chapters.AsNoTracking().AnyAsync(c => c.FileName == "pending.cbz", ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveMangaAsync_LoadsPreflightAndIndexSnapshotsOnFreshContextsNotSharedCircuitContext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateTestLibrary("Fresh Context Source");
        Library targetLibrary = CreateTestLibrary("Fresh Context Target");
        Manga manga = CreateTestManga(sourceLibrary, "Test Manga");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, targetLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        string targetRelative = ChapterArchivePath.Relative("Test Manga", chapter.FileName);
        string targetPath = Path.Combine(targetLibrary.NotUpscaledLibraryPath, targetRelative);

        var interceptor = new RejectSharedContextIndexLoadInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        interceptor.SharedContext = db;
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedTarget = await db.Libraries.FirstAsync(l => l.Id == targetLibrary.Id, ct);
        var mover = new MangaLibraryMover(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await mover.MoveMangaAsync(trackedManga, trackedTarget, ct);

        Assert.Equal(0, interceptor.Violations);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
    }

    private sealed class RejectSharedContextIndexLoadInterceptor : DbCommandInterceptor
    {
        private int _violations;

        public ApplicationDbContext? SharedContext { get; set; }

        public int Violations => Volatile.Read(ref _violations);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            Reject(command, eventData);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Reject(command, eventData);
            return ValueTask.FromResult(result);
        }

        private void Reject(DbCommand command, CommandEventData eventData)
        {
            if (
                SharedContext is null
                || !ReferenceEquals(eventData.Context, SharedContext)
                || !command
                    .CommandText.TrimStart()
                    .StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                || !command.CommandText.Contains(
                    "FROM \"Chapters\"",
                    StringComparison.OrdinalIgnoreCase
                )
                || !command.CommandText.Contains(
                    "JOIN \"MangaSeries\"",
                    StringComparison.OrdinalIgnoreCase
                )
                || !command.CommandText.Contains(
                    "\"LibraryId\"",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                return;
            }

            Interlocked.Increment(ref _violations);
            throw new InvalidOperationException(
                "original archive index load executed on the shared circuit context"
            );
        }
    }

    private static bool PathsEqual(string first, string second) =>
        string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );

    private Library CreateTestLibrary(string name, bool hasUpscaledPath = true)
    {
        var notUpscaledPath = Path.Combine(_tempDir, $"{name}_not_upscaled");
        var upscaledPath = hasUpscaledPath ? Path.Combine(_tempDir, $"{name}_upscaled") : null;

        Directory.CreateDirectory(notUpscaledPath);
        if (upscaledPath != null)
        {
            Directory.CreateDirectory(upscaledPath);
        }

        return new Library
        {
            Id = TestIds.Next(),
            Name = name,
            NotUpscaledLibraryPath = notUpscaledPath,
            UpscaledLibraryPath = upscaledPath,
        };
    }

    private Manga CreateTestManga(Library library, string title)
    {
        return new Manga
        {
            Id = TestIds.Next(),
            PrimaryTitle = title,
            Library = library,
            LibraryId = library.Id,
            Chapters = new List<Chapter>(),
        };
    }

    private Chapter CreateTestChapter(Manga manga, string fileName, bool isUpscaled = false)
    {
        var relativePath = Path.Combine(manga.PrimaryTitle, fileName);
        return new Chapter
        {
            Id = TestIds.Next(),
            FileName = fileName,
            RelativePath = relativePath,
            Manga = manga,
            MangaId = manga.Id,
            IsUpscaled = isUpscaled,
        };
    }

    private sealed class FailingSaveChangesInterceptor : SaveChangesInterceptor
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public Action? OnSavingChanges { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Trigger();
            throw new InvalidOperationException("injected post-commit save failure");
        }

        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result
        )
        {
            Trigger();
            throw new InvalidOperationException("injected post-commit save failure");
        }

        private void Trigger()
        {
            Interlocked.Increment(ref _attempts);
            OnSavingChanges?.Invoke();
        }
    }

    private sealed class FailingUpdateCommandInterceptor : DbCommandInterceptor
    {
        private int _updateAttempts;

        public int UpdateAttempts => Volatile.Read(ref _updateAttempts);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            ThrowIfUpdate(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            ThrowIfUpdate(command);
            return result;
        }

        private void ThrowIfUpdate(DbCommand command)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _updateAttempts);
                throw new InvalidOperationException("injected library move database failure");
            }
        }
    }

    private sealed class FailingMoveFileSystem(IFileSystem inner, string failingSourcePath)
        : IFileSystem
    {
        public void Move(string sourceFileName, string destFileName)
        {
            if (string.Equals(sourceFileName, failingSourcePath, StringComparison.Ordinal))
            {
                throw new IOException("injected move failure");
            }

            inner.Move(sourceFileName, destFileName);
        }

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            if (string.Equals(sourceFileName, failingSourcePath, StringComparison.Ordinal))
            {
                throw new IOException("injected move failure");
            }

            inner.Move(sourceFileName, destFileName, overwrite);
        }

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => inner.ApplyPermissions(path);

        public bool FileExists(string path) => inner.FileExists(path);
    }

    /// <summary>
    ///     Counts the SELECT queries that rebuild a full library original-archive index: the
    ///     index loader is the only query that selects the chapter projection by joining
    ///     <c>Chapters</c> against <c>MangaSeries</c> filtered on the library, while the
    ///     mover's own per-manga chapter queries filter <c>Chapters</c> by <c>MangaId</c>
    ///     alone and never join. Requiring a SELECT statement matters per provider:
    ///     PostgreSQL composes several INSERT/UPDATE/DELETE statements into one CommandText
    ///     (e.g. the seeding inserts across tables) and those write commands still pass
    ///     through reader interception, so their text can mention both tables without being
    ///     an index load.
    /// </summary>
    private sealed class IndexLoadCountInterceptor(Action? onIndexLoad = null)
        : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public bool Enabled { get; set; } = true;

        public Action? BeforeIndexLoad { get; set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            InvokeBeforeIndexLoad(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            InvokeBeforeIndexLoad(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            CountIndexLoad(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            CountIndexLoad(command);
            return result;
        }

        private void InvokeBeforeIndexLoad(DbCommand command)
        {
            if (Enabled && IsIndexLoad(command.CommandText))
            {
                BeforeIndexLoad?.Invoke();
            }
        }

        private void CountIndexLoad(DbCommand command)
        {
            if (Enabled && IsIndexLoad(command.CommandText))
            {
                Interlocked.Increment(ref _count);
                onIndexLoad?.Invoke();
            }
        }

        private static bool IsIndexLoad(string text) =>
            text.AsSpan().TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            && text.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
            && text.Contains("JOIN \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
            && text.Contains("\"LibraryId\"", StringComparison.OrdinalIgnoreCase);
    }
}
