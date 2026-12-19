using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

public class MangaMetadataChangerTests : IAsyncDisposable
{
    private readonly ApplicationDbContext _dbContext;
    private readonly MangaMetadataChanger _metadataChanger;
    private readonly IChapterChangedNotifier _mockChapterChangedNotifier;
    private readonly IDialogService _mockDialogService;
    private readonly IFileSystem _mockFileSystem;
    private readonly ILogger<MangaMetadataChanger> _mockLogger;
    private readonly IMetadataHandlingService _mockMetadataHandling;
    private readonly ITaskQueue _mockTaskQueue;
    private readonly string _tempDir;
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly IStringLocalizer<MangaMetadataChanger> _mockLocalizer;

    public MangaMetadataChangerTests()
    {
        // Create SQLite in-memory database
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        // Create mocks
        _mockMetadataHandling = Substitute.For<IMetadataHandlingService>();
        _mockDialogService = Substitute.For<IDialogService>();
        _mockLogger = Substitute.For<ILogger<MangaMetadataChanger>>();
        _mockTaskQueue = Substitute.For<ITaskQueue>();
        _mockFileSystem = Substitute.For<IFileSystem>();
        _mockChapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        _mockLocalizer = Substitute.For<IStringLocalizer<MangaMetadataChanger>>();

        _mockLocalizer["Dialog_MergeManga_Title"]
            .Returns(
                new LocalizedString(
                    "Dialog_MergeManga_Title",
                    "Merge into existing manga of same name?"
                )
            );
        _mockLocalizer["Dialog_MergeManga_Content"]
            .Returns(
                new LocalizedString(
                    "Dialog_MergeManga_Content",
                    "The title you are trying to rename to already has an existing entry. Do you want to merge this manga into the existing one?"
                )
            );
        _mockLocalizer["Dialog_MergeManga_Merge"]
            .Returns(new LocalizedString("Dialog_MergeManga_Merge", "Merge"));
        _mockLocalizer["Dialog_MergeManga_Cancel"]
            .Returns(new LocalizedString("Dialog_MergeManga_Cancel", "Cancel"));
        _mockLocalizer["Error_ChapterFileNotFound"]
            .Returns(new LocalizedString("Error_ChapterFileNotFound", "Chapter file not found"));
        _mockLocalizer["Error_MangaOrLibraryNotFound"]
            .Returns(
                new LocalizedString(
                    "Error_MangaOrLibraryNotFound",
                    "Chapter manga or library not found"
                )
            );
        _mockLocalizer["Error_UpscaledLibraryPathNotSet"]
            .Returns(
                new LocalizedString(
                    "Error_UpscaledLibraryPathNotSet",
                    "Upscaled library path not set"
                )
            );

        _tempDir = Path.Combine(Path.GetTempPath(), $"metadata_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);

        _metadataChanger = new MangaMetadataChanger(
            _mockMetadataHandling,
            _dbContext,
            _mockDialogService,
            _mockLogger,
            _mockTaskQueue,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            _mockLocalizer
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
    public async Task ChangeMangaTitle_WithNewTitle_ShouldUpdateTitleAndChapters()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "dummy content",
            TestContext.Current.CancellationToken
        );

        var newTitle = "New Title";
        var newChapterPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            PathEscaper.EscapeFileName(newTitle),
            PathEscaper.EscapeFileName(chapter.FileName)
        );
        var metadata = new ExtractedMetadata("Original Title", "Chapter 1", "1");

        // Set up mocks - source file exists, target doesn't
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(metadata));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);

        // Verify old title was added to alternatives
        Assert.Contains(manga.OtherTitles, t => t.Title == "Original Title");

        // Verify metadata was updated
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(chapterPath,
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                Arg.Is<ExtractedMetadata>(m => m.Series == newTitle));

        // Verify file operations
        _mockFileSystem.Received().CreateDirectory(Arg.Any<string>());
        _mockFileSystem.Received().Move(Arg.Any<string>(), Arg.Any<string>());

        // Verify notification
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, false);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithProgress_ShouldReportProgress()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "dummy content",
            TestContext.Current.CancellationToken
        );

        var newTitle = "New Title";
        var newChapterPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            PathEscaper.EscapeFileName(newTitle),
            PathEscaper.EscapeFileName(chapter.FileName)
        );
        var metadata = new ExtractedMetadata("Original Title", "Chapter 1", "1");

        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(metadata));

        var reports = new List<MangaRenameProgress>();
        var progress = new SynchronousProgress<MangaRenameProgress>(reports.Add);

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            progress: progress,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Contains(reports, r => r.Phase == RenamePhase.Checking);
        Assert.Contains(reports, r => r.Phase == RenamePhase.Moving);
        Assert.Equal(RenamePhase.Completed, reports[^1].Phase);
        Assert.Equal(reports[^1].Total, reports[^1].Current);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithDotTitle_ShouldSanitizeDirectoryAndKeepMetadata()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "dummy content",
            TestContext.Current.CancellationToken
        );

        var newTitle = "...";
        var sanitizedDirectory = PathEscaper.EscapeDirectoryName(newTitle);
        var newChapterPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            sanitizedDirectory,
            PathEscaper.EscapeFileName(chapter.FileName)
        );
        var metadata = new ExtractedMetadata("Original Title", "Chapter 1", "1");

        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(metadata));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.NotEqual(newTitle, sanitizedDirectory);

        // Metadata keeps the original title while the on-disk directory is sanitized.
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(chapterPath,
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                Arg.Is<ExtractedMetadata>(m => m.Series == newTitle));
        _mockFileSystem.Received().Move(chapterPath, newChapterPath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_ToExistingTitle_ShouldPromptForMerge()
    {
        // Arrange
        var library = CreateTestLibrary();
        var existingManga = CreateTestManga(library, "Existing Title");
        var currentManga = CreateTestManga(library, "Current Title");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(existingManga, currentManga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Mock dialog service to return true for merge consent
        _mockDialogService
            .ShowMessageBoxAsync(
                "Merge into existing manga of same name?",
                "The title you are trying to rename to already has an existing entry. Do you want to merge this manga into the existing one?",
                "Merge",
                cancelText: "Cancel"
            )
            .Returns(Task.FromResult<bool?>(true));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            currentManga,
            "Existing Title",
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Merged, result);

        // Verify merge task was enqueued
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<MergeMangaTask>(t =>
                    t.IntoMangaId == existingManga.Id && t.ToMerge.Contains(currentManga.Id)
                )
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_ToExistingTitleWithCancelledMerge_ShouldReturnCancelled()
    {
        // Arrange
        var library = CreateTestLibrary();
        var existingManga = CreateTestManga(library, "Existing Title");
        var currentManga = CreateTestManga(library, "Current Title");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(existingManga, currentManga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Mock dialog service to return false for merge consent
        _mockDialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                cancelText: Arg.Any<string>()
            )
            .Returns(Task.FromResult<bool?>(false));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            currentManga,
            "Existing Title",
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Cancelled, result);

        // Verify no merge task was enqueued
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<MergeMangaTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeChapterTitle_ShouldUpdateBothNotUpscaledAndUpscaledFiles()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var notUpscaledPath = chapter.NotUpscaledFullPath;
        var upscaledPath = chapter.UpscaledFullPath!;

        Directory.CreateDirectory(Path.GetDirectoryName(notUpscaledPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(
            notUpscaledPath,
            "dummy content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            upscaledPath,
            "dummy upscaled content",
            TestContext.Current.CancellationToken
        );

        var metadata = new ExtractedMetadata("Test Manga", "Old Chapter Title", "1");
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(metadata));

        var newTitle = "New Chapter Title";

        // Act
        await _metadataChanger.ChangeChapterTitle(chapter, newTitle);

        // Assert
        // Verify both files were updated
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                notUpscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.ChapterTitle == newTitle)
            );
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                upscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.ChapterTitle == newTitle)
            );
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeChapterTitle_WithNonUpscaledChapter_ShouldOnlyUpdateOneFile()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: false);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var notUpscaledPath = chapter.NotUpscaledFullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(notUpscaledPath)!);
        await File.WriteAllTextAsync(
            notUpscaledPath,
            "dummy content",
            TestContext.Current.CancellationToken
        );

        var metadata = new ExtractedMetadata("Test Manga", "Old Chapter Title", "1");
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(notUpscaledPath)
            .Returns(Task.FromResult(metadata));

        var newTitle = "New Chapter Title";

        // Act
        await _metadataChanger.ChangeChapterTitle(chapter, newTitle);

        // Assert
        // Verify only not-upscaled file was updated
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                notUpscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.ChapterTitle == newTitle)
            );

        // Verify no other WriteComicInfo calls were made
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WithMissingFile_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        var nonExistentPath = "nonexistent.cbz";
        var newTitle = "New Title";

        // Act & Assert
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _metadataChanger.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, nonExistentPath)
        );

        Assert.Contains("Chapter file not found", exception.Message);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WithNullManga_ShouldThrowArgumentNullException()
    {
        // Arrange
        var chapter = new Chapter
        {
            Id = 1,
            FileName = "chapter1.cbz",
            RelativePath = "Test Manga/chapter1.cbz",
            Manga = null!, // Null manga
            IsUpscaled = true,
        };

        var chapterPath = Path.Combine(_tempDir, "chapter1.cbz");
        File.WriteAllText(chapterPath, "dummy content");

        var newTitle = "New Title";

        _mockFileSystem.FileExists(chapterPath).Returns(true);

        // Act & Assert
        var exception = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            _metadataChanger.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, chapterPath)
        );

        Assert.Contains("Chapter manga or library not found", exception.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithMissingChapterFile_ShouldSkipChapterAndContinue()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter1 = CreateTestChapter(manga, "chapter1.cbz");
        var chapter2 = CreateTestChapter(manga, "chapter2.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddRangeAsync(chapter1, chapter2);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Only create file for chapter2, chapter1 is missing
        var chapter1Path = Path.Combine(library.NotUpscaledLibraryPath, chapter1.RelativePath);
        var chapter2Path = Path.Combine(library.NotUpscaledLibraryPath, chapter2.RelativePath);
        var newTitle = "New Title";
        var newChapter2Path = Path.Combine(
            library.NotUpscaledLibraryPath,
            PathEscaper.EscapeFileName(newTitle),
            PathEscaper.EscapeFileName(chapter2.FileName)
        );

        Directory.CreateDirectory(Path.GetDirectoryName(chapter2Path)!);
        await File.WriteAllTextAsync(
            chapter2Path,
            "dummy content",
            TestContext.Current.CancellationToken
        );

        var metadata = new ExtractedMetadata("Original Title", "Chapter 2", "2");

        // Set up mocks - chapter1 missing, chapter2 exists, no target conflicts
        _mockFileSystem.FileExists(chapter1Path).Returns(false);
        _mockFileSystem.FileExists(chapter2Path).Returns(true);
        _mockFileSystem.FileExists(newChapter2Path).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapter2Path)
            .Returns(Task.FromResult(metadata));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);

        // Verify warning was logged for missing chapter1
        _mockLogger.ReceivedWithAnyArgs().LogWarning(default!);

        // Verify chapter2 was processed
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                chapter2Path,
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                Arg.Is<ExtractedMetadata>(m => m.Series == newTitle)
            );
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithFileConflict_ShouldCancelEarly()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create source file
        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "dummy content",
            TestContext.Current.CancellationToken
        );

        // Create conflicting target file
        var newTitle = "New Title";
        var targetPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            PathEscaper.EscapeFileName(newTitle),
            PathEscaper.EscapeFileName(chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            targetPath,
            "existing content",
            TestContext.Current.CancellationToken
        );

        var metadata = new ExtractedMetadata("Original Title", "Chapter 1", "1");

        // Set up mocks - both source and target files exist (conflict)
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(targetPath).Returns(true); // This should cause conflict
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(metadata));

        var originalTitle = manga.PrimaryTitle;

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Cancelled, result);

        // Verify no database changes were made
        Assert.Equal(originalTitle, manga.PrimaryTitle);
        Assert.DoesNotContain(manga.OtherTitles, t => t.Title == originalTitle);

        // Verify no file operations were performed
        _mockFileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());

        // Verify warning was logged about file conflict
        _mockLogger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("already exists")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithMissingSourceFile_ShouldSkipFileAndContinue()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Don't create the source file - it's missing
        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);

        // Set up mocks - source file missing
        _mockFileSystem.FileExists(chapterPath).Returns(false);

        var newTitle = "New Title";
        var originalTitle = manga.PrimaryTitle;

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);

        // Verify title was still updated (operation succeeds with warning)
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Contains(manga.OtherTitles, t => t.Title == originalTitle);

        // Verify warning was logged for missing file
        _mockLogger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("not found")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );

        // Verify no file operations were performed due to missing source
        _mockFileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithValidOperation_ShouldPerformFileSystemActions()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var newTitle = "New Title";
        var newChapterPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            PathEscaper.EscapeFileName(newTitle),
            PathEscaper.EscapeFileName(chapter.FileName)
        );

        var metadata = new ExtractedMetadata("Original Title", "Chapter 1", "1");

        // Set up mocks - source file exists, target doesn't
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(metadata));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);

        // Verify file system operations were performed
        _mockFileSystem.Received(1).CreateDirectory(Arg.Any<string>());
        _mockFileSystem.Received(1).Move(chapterPath, newChapterPath);

        // Verify metadata was updated
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(chapterPath,
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                Arg.Is<ExtractedMetadata>(m => m.Series == newTitle));
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithTargetFileExists_ShouldNotPerformFileOperations()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var newTitle = "New Title";
        var newChapterPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            PathEscaper.EscapeFileName(newTitle),
            PathEscaper.EscapeFileName(chapter.FileName)
        );

        var metadata = new ExtractedMetadata("Original Title", "Chapter 1", "1");
        var originalTitle = manga.PrimaryTitle;

        // Set up mocks - both source and target files exist (conflict)
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(newChapterPath).Returns(true); // This should cause conflict
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(metadata));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Cancelled, result);

        // Verify no database changes were made
        Assert.Equal(originalTitle, manga.PrimaryTitle);
        Assert.DoesNotContain(manga.OtherTitles, t => t.Title == originalTitle);

        // Verify NO file operations were performed due to conflict detection
        _mockFileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());

        // Verify NO metadata updates were attempted
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithUpscaledChapter_ShouldHandleBothFiles()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var newTitle = "New Title";
        var newChapterPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            PathEscaper.EscapeFileName(newTitle),
            PathEscaper.EscapeFileName(chapter.FileName)
        );
        var newUpscaledPath = Path.Combine(
            library.UpscaledLibraryPath!,
            PathEscaper.EscapeFileName(newTitle),
            PathEscaper.EscapeFileName(chapter.FileName)
        );

        var metadata = new ExtractedMetadata("Original Title", "Chapter 1", "1");

        // Set up mocks - all source files exist, no target conflicts. The new upscaled path is
        // absent during pre-flight and the helper's target check, then present after the move.
        int newUpscaledChecks = 0;
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(upscaledPath).Returns(true);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockFileSystem
            .FileExists(newUpscaledPath)
            .Returns(_ => Interlocked.Increment(ref newUpscaledChecks) > 2);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(metadata));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);

        // Verify file system operations were performed for both files
        _mockFileSystem.Received(2).CreateDirectory(Arg.Any<string>()); // Once for each file
        _mockFileSystem.Received(1).Move(chapterPath, newChapterPath);
        _mockFileSystem.Received(1).Move(upscaledPath, newUpscaledPath);

        // Verify metadata was updated for both files
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(chapterPath, Arg.Is<ExtractedMetadata>(m => m.Series == newTitle));
        _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                upscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == newTitle)
            );
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithUpscaledFileConflict_ShouldNotPerformAnyFileOperations()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var newTitle = "New Title";
        var newUpscaledPath = Path.Combine(
            library.UpscaledLibraryPath!,
            PathEscaper.EscapeFileName(newTitle),
            PathEscaper.EscapeFileName(chapter.FileName)
        );

        var metadata = new ExtractedMetadata("Original Title", "Chapter 1", "1");
        var originalTitle = manga.PrimaryTitle;

        // Set up mocks - source files exist, but upscaled target conflicts
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(upscaledPath).Returns(true);
        _mockFileSystem.FileExists(newUpscaledPath).Returns(true); // Conflict in upscaled file
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(metadata));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Cancelled, result);

        // Verify no database changes were made
        Assert.Equal(originalTitle, manga.PrimaryTitle);

        // Verify NO file operations were performed due to conflict detection
        _mockFileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());

        // Verify NO metadata updates were attempted
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithUpscaledFileOnDiskButNotMarked_ShouldMoveAndUpdateMetadata()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: false);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var newTitle = "New Title";
        var newChapterPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative(newTitle, chapter.FileName)
        );
        var newUpscaledPath = Path.Combine(
            library.UpscaledLibraryPath!,
            ChapterArchivePath.Relative(newTitle, chapter.FileName)
        );

        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "original",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            upscaledPath,
            "upscaled",
            TestContext.Current.CancellationToken
        );

        // The row is not marked upscaled, but an upscaled archive exists at the old title path.
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        var result = await changer.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(ChapterArchivePath.Relative(newTitle, chapter.FileName), chapter.RelativePath);
        Assert.True(File.Exists(newChapterPath));
        Assert.False(File.Exists(chapterPath));
        Assert.True(File.Exists(newUpscaledPath));
        Assert.False(File.Exists(upscaledPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(upscaledPath)!));
        Assert.Equal(
            "upscaled",
            await File.ReadAllTextAsync(newUpscaledPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                upscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == newTitle)
            );
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_ShouldMoveToNewTitlePathAndUpdateRelativePath()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var newTitle = "New Title";
        var canonicalRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var origUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var newUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(origUpscaledPath)!);
        await File.WriteAllTextAsync(
            origUpscaledPath,
            "upscaled-bytes",
            TestContext.Current.CancellationToken
        );

        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(origUpscaledPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, origUpscaledPath);

        // Assert
        Assert.True(File.Exists(newUpscaledPath));
        Assert.False(File.Exists(origUpscaledPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(origUpscaledPath)!));
        Assert.Equal(
            "upscaled-bytes",
            await File.ReadAllTextAsync(newUpscaledPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(canonicalRelative, chapter.RelativePath);

        // The new relative path is persisted, not just set on the tracked entity.
        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(reloaded);
        Assert.Equal(canonicalRelative, reloaded!.RelativePath);

        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                origUpscaledPath,
                Arg.Is<ExtractedMetadata>(m =>
                    m.Series == newTitle && m.ChapterTitle == "Chapter 1"
                )
            );
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WhenTargetAlreadyExistsAndIsByteIdentical_ShouldKeepTargetAndRemoveSource()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        var newTitle = "New Title";
        var canonicalRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        chapter.RelativePath = canonicalRelative;

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var originalPath = chapter.NotUpscaledFullPath;
        var sourcePath = Path.Combine(library.UpscaledLibraryPath!, "Old Title", chapter.FileName);
        var targetPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);

        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            originalPath,
            "original",
            TestContext.Current.CancellationToken
        );
        // Only a byte-identical duplicate may be deleted; page-name equality is not enough.
        await File.WriteAllTextAsync(
            sourcePath,
            "valid-target",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            targetPath,
            "valid-target",
            TestContext.Current.CancellationToken
        );

        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, sourcePath);

        // Assert
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "valid-target",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        Assert.False(File.Exists(sourcePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(sourcePath)!));
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(targetPath, Arg.Is<ExtractedMetadata>(m => m.Series == newTitle));
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(sourcePath, Arg.Any<ExtractedMetadata>());
        await _mockMetadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WhenTargetExistsWithDifferentBytes_PreservesBothAndEnqueuesIntegrityRecovery()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        var newTitle = "New Title";
        var canonicalRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var originalPath = chapter.NotUpscaledFullPath;
        var sourcePath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var targetPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);

        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            originalPath,
            "original",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            sourcePath,
            "valid-source",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            targetPath,
            "invalid-target",
            TestContext.Current.CancellationToken
        );

        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));
        // Old page-name logic would have replaced the target; differing bytes must preserve both.
        _mockMetadataHandling
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult(true));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, sourcePath);

        // Assert: both files and their bytes are preserved, metadata is not rewritten, the row points
        // at the canonical path, and integrity recovery is scheduled.
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "valid-source",
            await File.ReadAllTextAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "invalid-target",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(canonicalRelative, chapter.RelativePath);
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _mockMetadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));

        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(canonicalRelative, reloaded!.RelativePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeChapterTitle_WithUpscaledFileOnDiskButNotMarked_ShouldUpdateBoth()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: false);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var notUpscaledPath = chapter.NotUpscaledFullPath;
        var upscaledPath = chapter.UpscaledFullPath!;
        Directory.CreateDirectory(Path.GetDirectoryName(notUpscaledPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(
            notUpscaledPath,
            "dummy content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            upscaledPath,
            "dummy upscaled content",
            TestContext.Current.CancellationToken
        );
        _mockFileSystem.FileExists(upscaledPath).Returns(true);

        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Test Manga", "Old", "1")));

        var newTitle = "New Chapter Title";

        // Act
        await _metadataChanger.ChangeChapterTitle(chapter, newTitle);

        // Assert
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                notUpscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.ChapterTitle == newTitle)
            );
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                upscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.ChapterTitle == newTitle)
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenPostCommitTargetExistsWithDifferentPages_PreservesBothAndEnqueuesIntegrityRecovery()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var originalRelative = chapter.RelativePath;
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(newChapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "source-content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            newChapterPath,
            "target-content",
            TestContext.Current.CancellationToken
        );

        // Pre-flight sees no target; a concurrent operation creates it before the move.
        int targetChecks = 0;
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem
            .FileExists(newChapterPath)
            .Returns(_ => Interlocked.Increment(ref targetChecks) > 1);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));
        _mockMetadataHandling
            .PagesEqualAsync(chapterPath, newChapterPath)
            .Returns(Task.FromResult(false));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(originalRelative, chapter.RelativePath);
        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(originalRelative, reloaded!.RelativePath);
        Assert.True(File.Exists(chapterPath));
        Assert.True(File.Exists(newChapterPath));
        Assert.Equal(
            "source-content",
            await File.ReadAllTextAsync(chapterPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "target-content",
            await File.ReadAllTextAsync(newChapterPath, TestContext.Current.CancellationToken)
        );
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenPostCommitTargetExistsWithIdenticalBytes_AdoptsTargetWithoutIntegrityRecovery()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(newChapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "identical-content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            newChapterPath,
            "identical-content",
            TestContext.Current.CancellationToken
        );

        int targetChecks = 0;
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem
            .FileExists(newChapterPath)
            .Returns(_ => Interlocked.Increment(ref targetChecks) > 1);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(newRelative, chapter.RelativePath);
        Assert.False(File.Exists(chapterPath));
        Assert.True(File.Exists(newChapterPath));
        Assert.Equal(
            "identical-content",
            await File.ReadAllTextAsync(newChapterPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                newChapterPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == newTitle)
            );
        await _mockMetadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, false);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenPostCommitTargetIsPhysicalAliasOfSource_PreservesPhysicalFileAndEnqueuesIntegrityRecovery()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var originalRelative = chapter.RelativePath;
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "only-physical-original",
            TestContext.Current.CancellationToken
        );
        bool linked = true;
        try
        {
            Directory.CreateSymbolicLink(
                Path.GetDirectoryName(newChapterPath)!,
                Path.GetDirectoryName(chapterPath)!
            );
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            linked = false;
        }

        Assert.SkipWhen(!linked, "Symbolic links are not supported in this environment.");
        Assert.True(File.Exists(newChapterPath));

        int targetChecks = 0;
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem
            .FileExists(newChapterPath)
            .Returns(_ => Interlocked.Increment(ref targetChecks) > 1);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert: the duplicate cannot be proven physically distinct, so both paths are preserved,
        // target metadata is not mutated, the row stays aligned with the original path, and
        // integrity recovery is scheduled.
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(originalRelative, chapter.RelativePath);
        Assert.True(File.Exists(chapterPath));
        Assert.True(File.Exists(newChapterPath));
        Assert.Equal(
            "only-physical-original",
            await File.ReadAllTextAsync(chapterPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "only-physical-original",
            await File.ReadAllTextAsync(newChapterPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenPostCommitTargetExistsWithEqualPagesButDifferentBytes_PreservesBothAndEnqueuesIntegrityRecovery()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var originalRelative = chapter.RelativePath;
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(newChapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "source-bytes-aaaa",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            newChapterPath,
            "target-bytes-bbbb",
            TestContext.Current.CancellationToken
        );

        int targetChecks = 0;
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem
            .FileExists(newChapterPath)
            .Returns(_ => Interlocked.Increment(ref targetChecks) > 1);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));
        // Page names match (old logic would have deleted the source), but bytes differ.
        _mockMetadataHandling
            .PagesEqualAsync(chapterPath, newChapterPath)
            .Returns(Task.FromResult(true));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(originalRelative, chapter.RelativePath);
        Assert.True(File.Exists(chapterPath));
        Assert.True(File.Exists(newChapterPath));
        Assert.Equal(
            "source-bytes-aaaa",
            await File.ReadAllTextAsync(chapterPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "target-bytes-bbbb",
            await File.ReadAllTextAsync(newChapterPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling.DidNotReceive().PagesEqualAsync(chapterPath, newChapterPath);
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenSourceVanishesAndTargetExists_ReconcilesTargetMetadata()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(newChapterPath)!);
        await File.WriteAllTextAsync(
            newChapterPath,
            "target-content",
            TestContext.Current.CancellationToken
        );

        // Source exists during pre-flight; it is gone (moved by a concurrent operation) by the
        // post-commit check, while the canonical target now exists. Target was not visible during
        // pre-flight because the mock is the gate.
        int sourceChecks = 0;
        int targetChecks = 0;
        _mockFileSystem
            .FileExists(chapterPath)
            .Returns(_ => Interlocked.Increment(ref sourceChecks) == 1);
        _mockFileSystem
            .FileExists(newChapterPath)
            .Returns(_ => Interlocked.Increment(ref targetChecks) > 1);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newRelative, chapter.RelativePath);
        Assert.False(File.Exists(chapterPath));
        Assert.True(File.Exists(newChapterPath));
        Assert.Equal(
            "target-content",
            await File.ReadAllTextAsync(newChapterPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                newChapterPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == newTitle)
            );
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, false);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenUpscaleSourceMissingAndTargetUnverified_EnqueuesIntegrityRecovery()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var currentUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var newUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(newUpscaledPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "original-content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            newUpscaledPath,
            "unverified-upscaled-target",
            TestContext.Current.CancellationToken
        );

        // Pre-flight sees the upscaled source; by post-commit time it is gone while the canonical
        // target exists on disk without a verifiable original to compare it against.
        int upscaledSourceChecks = 0;
        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem
            .FileExists(currentUpscaledPath)
            .Returns(_ => Interlocked.Increment(ref upscaledSourceChecks) == 1);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(newRelative, chapter.RelativePath);
        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(newRelative, reloaded!.RelativePath);
        Assert.False(File.Exists(currentUpscaledPath));
        Assert.True(File.Exists(newUpscaledPath));
        Assert.Equal(
            "unverified-upscaled-target",
            await File.ReadAllTextAsync(newUpscaledPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(newUpscaledPath, Arg.Any<ExtractedMetadata>());
        _mockFileSystem.DidNotReceive().Move(currentUpscaledPath, Arg.Any<string>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenPostCommitMoveThrows_ReturnsOkAndEnqueuesIntegrityRecovery()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var originalRelative = chapter.RelativePath;
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "source-content",
            TestContext.Current.CancellationToken
        );

        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));
        _mockFileSystem
            .When(x => x.Move(chapterPath, newChapterPath))
            .Do(_ => throw new IOException("disk full"));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(originalRelative, chapter.RelativePath);
        Assert.True(File.Exists(chapterPath));
        Assert.False(File.Exists(newChapterPath));
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenSourceAndTargetBothMissingPostCommit_EnqueuesIntegrityRecovery()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);

        // Pre-flight sees the source, but by post-commit it vanished and no target exists.
        int sourceChecks = 0;
        _mockFileSystem
            .FileExists(chapterPath)
            .Returns(_ => Interlocked.Increment(ref sourceChecks) == 1);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert: the missing original means the row is not rolled back to the dead old path.
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(newRelative, chapter.RelativePath);
        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(newRelative, reloaded!.RelativePath);
        Assert.False(File.Exists(chapterPath));
        Assert.False(File.Exists(newChapterPath));
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenOriginalVanishesPostCommitWithExistingUpscale_LeavesRowCanonicalAndPreservesOldUpscale()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        var newUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(
            upscaledPath,
            "upscaled-bytes",
            TestContext.Current.CancellationToken
        );

        // Pre-flight sees the source; by post-commit it vanished and no target exists.
        int sourceChecks = 0;
        _mockFileSystem
            .FileExists(chapterPath)
            .Returns(_ => Interlocked.Increment(ref sourceChecks) == 1);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockFileSystem.FileExists(upscaledPath).Returns(true);
        _mockFileSystem.FileExists(newUpscaledPath).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert: row stays canonical (not rolled back to the dead original path), the old upscale is
        // untouched at its old path, and recovery is enqueued.
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(newRelative, chapter.RelativePath);
        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(newRelative, reloaded!.RelativePath);
        Assert.False(File.Exists(chapterPath));
        Assert.False(File.Exists(newChapterPath));
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(
            "upscaled-bytes",
            await File.ReadAllTextAsync(upscaledPath, TestContext.Current.CancellationToken)
        );
        Assert.False(File.Exists(newUpscaledPath));
        _mockFileSystem.DidNotReceive().Move(chapterPath, newChapterPath);
        _mockFileSystem.DidNotReceive().Move(upscaledPath, newUpscaledPath);
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenOriginalMoveFails_LeavesUpscaledAtOldPathAndRollsBackRelativePath()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var originalRelative = chapter.RelativePath;
        var upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        var newUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "original-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            upscaledPath,
            "upscaled-bytes",
            TestContext.Current.CancellationToken
        );

        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockFileSystem.FileExists(upscaledPath).Returns(true);
        _mockFileSystem.FileExists(newUpscaledPath).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));
        _mockFileSystem
            .When(x => x.Move(chapterPath, newChapterPath))
            .Do(_ => throw new IOException("original locked"));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert: the original move was attempted and failed; the upscaled file stays untouched at
        // its old path and the chapter row is rolled back so it aligns with the old files.
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(originalRelative, chapter.RelativePath);
        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(originalRelative, reloaded!.RelativePath);

        _mockFileSystem.Received(1).Move(chapterPath, newChapterPath);
        _mockFileSystem.DidNotReceive().Move(upscaledPath, newUpscaledPath);
        Assert.False(File.Exists(newChapterPath));
        Assert.False(File.Exists(newUpscaledPath));
        Assert.True(File.Exists(chapterPath));
        Assert.Equal(
            "original-bytes",
            await File.ReadAllTextAsync(chapterPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(
            "upscaled-bytes",
            await File.ReadAllTextAsync(upscaledPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(chapterPath, Arg.Is<ExtractedMetadata>(m => m.Series == newTitle));
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(upscaledPath, Arg.Any<ExtractedMetadata>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WithOriginalMetadataFailureAndNoAlternativeTitle_PreservesBothArchivesAndRollsBackRelativePath()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var originalRelative = chapter.RelativePath;
        var upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        var newUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "original-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            upscaledPath,
            "upscaled-bytes",
            TestContext.Current.CancellationToken
        );

        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));
        _mockMetadataHandling
            .When(x => x.WriteComicInfoAsync(chapterPath, Arg.Any<ExtractedMetadata>()))
            .Do(_ => throw new IOException("metadata write failed"));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        var result = await changer.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert: original metadata write failed, so the upscaled file is not moved and the row stays
        // aligned with both preserved old archives; old title is not recorded as an alternative.
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.DoesNotContain(manga.OtherTitles, t => t.Title == "Original Title");
        Assert.Equal(originalRelative, chapter.RelativePath);
        Assert.True(File.Exists(chapterPath));
        Assert.Equal(
            "original-bytes",
            await File.ReadAllTextAsync(chapterPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(
            "upscaled-bytes",
            await File.ReadAllTextAsync(upscaledPath, TestContext.Current.CancellationToken)
        );
        Assert.False(File.Exists(newChapterPath));
        Assert.False(File.Exists(newUpscaledPath));
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(chapterPath, Arg.Is<ExtractedMetadata>(m => m.Series == newTitle));
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(upscaledPath, Arg.Any<ExtractedMetadata>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));

        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(originalRelative, reloaded!.RelativePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenUpscaledMoveFails_OriginalMovesAndSourceIsPreserved()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var newTitle = "New Title";
        var newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        var newUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "original-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            upscaledPath,
            "upscaled-bytes",
            TestContext.Current.CancellationToken
        );

        _mockFileSystem.FileExists(chapterPath).Returns(true);
        _mockFileSystem.FileExists(newChapterPath).Returns(false);
        _mockFileSystem.FileExists(upscaledPath).Returns(true);
        _mockFileSystem.FileExists(newUpscaledPath).Returns(false);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Original Title", "Chapter 1", "1")));
        _mockFileSystem
            .When(x => x.Move(upscaledPath, newUpscaledPath))
            .Do(_ => throw new IOException("upscaled locked"));

        // Act
        var result = await _metadataChanger.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(newRelative, chapter.RelativePath);
        _mockFileSystem.Received(1).Move(chapterPath, newChapterPath);
        _mockFileSystem.Received(1).Move(upscaledPath, newUpscaledPath);
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, false);
        Assert.True(File.Exists(upscaledPath));
        Assert.Equal(
            "upscaled-bytes",
            await File.ReadAllTextAsync(upscaledPath, TestContext.Current.CancellationToken)
        );
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WithLegacyRowPathAndUnchangedTitle_KeepsRelativePathAndFiles()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        var legacyRelative = Path.Combine("Legacy", chapter.FileName);
        chapter.RelativePath = legacyRelative;

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var canonicalRelative = ChapterArchivePath.Relative("Old Title", chapter.FileName);
        var legacyOriginalPath = Path.Combine(library.NotUpscaledLibraryPath, legacyRelative);
        var legacyUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, legacyRelative);
        var canonicalOriginalPath = Path.Combine(library.NotUpscaledLibraryPath, canonicalRelative);
        var canonicalUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyUpscaledPath)!);
        await File.WriteAllTextAsync(
            legacyOriginalPath,
            "original-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            legacyUpscaledPath,
            "upscaled-bytes",
            TestContext.Current.CancellationToken
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(legacyUpscaledPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Wrong Series", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, "Old Title", legacyUpscaledPath);

        // Assert: the legacy row path and both legacy files stay in place; metadata is corrected.
        Assert.Equal(legacyRelative, chapter.RelativePath);
        Assert.False(File.Exists(canonicalOriginalPath));
        Assert.False(File.Exists(canonicalUpscaledPath));
        Assert.True(File.Exists(legacyOriginalPath));
        Assert.True(File.Exists(legacyUpscaledPath));
        Assert.Equal(
            "upscaled-bytes",
            await File.ReadAllTextAsync(legacyUpscaledPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                legacyUpscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "Old Title")
            );
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());

        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(legacyRelative, reloaded!.RelativePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WithLegacyRowPathButOriginalAtCanonical_MovesUpscaledAndUpdatesRelativePath()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        var legacyRelative = Path.Combine("Legacy", chapter.FileName);
        chapter.RelativePath = legacyRelative;

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var canonicalRelative = ChapterArchivePath.Relative("Old Title", chapter.FileName);
        var canonicalOriginalPath = Path.Combine(library.NotUpscaledLibraryPath, canonicalRelative);
        var legacyUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, legacyRelative);
        var canonicalUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyUpscaledPath)!);
        await File.WriteAllTextAsync(
            canonicalOriginalPath,
            "original-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            legacyUpscaledPath,
            "upscaled-bytes",
            TestContext.Current.CancellationToken
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(legacyUpscaledPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Wrong Series", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, "Old Title", legacyUpscaledPath);

        // Assert: the original is at the canonical path, so the upscaled file and row follow it.
        Assert.Equal(canonicalRelative, chapter.RelativePath);
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal(
            "original-bytes",
            await File.ReadAllTextAsync(
                canonicalOriginalPath,
                TestContext.Current.CancellationToken
            )
        );
        Assert.True(File.Exists(canonicalUpscaledPath));
        Assert.False(File.Exists(legacyUpscaledPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(legacyUpscaledPath)!));
        Assert.Equal(
            "upscaled-bytes",
            await File.ReadAllTextAsync(
                canonicalUpscaledPath,
                TestContext.Current.CancellationToken
            )
        );
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                legacyUpscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "Old Title")
            );
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());

        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(canonicalRelative, reloaded!.RelativePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WithLegacyRowAndDifferingCanonicalOriginal_KeepsRelativePathAndFiles()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        var legacyRelative = Path.Combine("Legacy", chapter.FileName);
        chapter.RelativePath = legacyRelative;

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var canonicalRelative = ChapterArchivePath.Relative("Old Title", chapter.FileName);
        var legacyOriginalPath = Path.Combine(library.NotUpscaledLibraryPath, legacyRelative);
        var legacyUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, legacyRelative);
        var canonicalOriginalPath = Path.Combine(library.NotUpscaledLibraryPath, canonicalRelative);
        var canonicalUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyUpscaledPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalOriginalPath)!);
        await File.WriteAllTextAsync(
            legacyOriginalPath,
            "legacy-original-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            legacyUpscaledPath,
            "legacy-upscaled-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            canonicalOriginalPath,
            "different-canonical-original-bytes",
            TestContext.Current.CancellationToken
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(legacyUpscaledPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Wrong Series", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, "Old Title", legacyUpscaledPath);

        // Assert: the legacy row/files stay untouched because the canonical original differs.
        Assert.Equal(legacyRelative, chapter.RelativePath);
        Assert.True(File.Exists(legacyOriginalPath));
        Assert.Equal(
            "legacy-original-bytes",
            await File.ReadAllTextAsync(legacyOriginalPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(legacyUpscaledPath));
        Assert.Equal(
            "legacy-upscaled-bytes",
            await File.ReadAllTextAsync(legacyUpscaledPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal(
            "different-canonical-original-bytes",
            await File.ReadAllTextAsync(
                canonicalOriginalPath,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(File.Exists(canonicalUpscaledPath));
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                legacyUpscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "Old Title")
            );
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());

        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(legacyRelative, reloaded!.RelativePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WithLegacyRowAndIdenticalCanonicalOriginal_MovesAndRebinds()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        var legacyRelative = Path.Combine("Legacy", chapter.FileName);
        chapter.RelativePath = legacyRelative;

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var canonicalRelative = ChapterArchivePath.Relative("Old Title", chapter.FileName);
        var legacyOriginalPath = Path.Combine(library.NotUpscaledLibraryPath, legacyRelative);
        var legacyUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, legacyRelative);
        var canonicalOriginalPath = Path.Combine(library.NotUpscaledLibraryPath, canonicalRelative);
        var canonicalUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyUpscaledPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalOriginalPath)!);
        await File.WriteAllTextAsync(
            legacyOriginalPath,
            "identical-original-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            canonicalOriginalPath,
            "identical-original-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            legacyUpscaledPath,
            "upscaled-bytes",
            TestContext.Current.CancellationToken
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(legacyUpscaledPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Wrong Series", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, "Old Title", legacyUpscaledPath);

        // Assert: identical canonical original allows the canonical move/rebind.
        Assert.Equal(canonicalRelative, chapter.RelativePath);
        Assert.True(File.Exists(canonicalOriginalPath));
        Assert.Equal(
            "identical-original-bytes",
            await File.ReadAllTextAsync(
                canonicalOriginalPath,
                TestContext.Current.CancellationToken
            )
        );
        Assert.True(File.Exists(legacyOriginalPath));
        Assert.True(File.Exists(canonicalUpscaledPath));
        Assert.Equal(
            "upscaled-bytes",
            await File.ReadAllTextAsync(
                canonicalUpscaledPath,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(File.Exists(legacyUpscaledPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(legacyUpscaledPath)!));
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                legacyUpscaledPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "Old Title")
            );
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());

        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(canonicalRelative, reloaded!.RelativePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WhenSourceMissingButTargetExists_ReconcilesTargetAndRelativePath()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var newTitle = "New Title";
        var canonicalRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var missingOldPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var targetPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        var originalPath = chapter.NotUpscaledFullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("Old Title", "Chapter 1", "1")
        );
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("Old Title", "Chapter 1", "1"),
            ValidUpscalerJson
        );

        var realMetadata = CreateRealMetadataHandling();
        var changer = CreateMetadataChanger(new GenericFileSystem(), realMetadata);

        // Act (the source is gone, but the canonical target is a verified upscaled archive)
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, missingOldPath);

        // Assert
        Assert.False(File.Exists(missingOldPath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(canonicalRelative, chapter.RelativePath);
        ComicInfoReadResult targetMetadata = await realMetadata.ReadComicInfoAsync(targetPath);
        Assert.True(targetMetadata.HasComicInfo);
        Assert.Equal(newTitle, targetMetadata.Metadata.Series);
        Assert.Equal("Chapter 1", targetMetadata.Metadata.ChapterTitle);
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());

        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(canonicalRelative, reloaded!.RelativePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WhenTargetSeriesIsAlternativeTitleLoadedFromDatabase_ReconcilesTarget()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Store the alternative title only in the database, not in manga.OtherTitles, so the
        // caller-supplied ownedSeriesTitles populated from persisted titles is what verifies the
        // adopted target archive.
        var storedAlternative = new MangaAlternativeTitle
        {
            MangaId = manga.Id,
            Title = "Database Alt Title",
        };
        _dbContext.MangaAlternativeTitles.Add(storedAlternative);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        _dbContext.Entry(storedAlternative).State = EntityState.Detached;
        _ = manga.OtherTitles.Remove(storedAlternative);
        Assert.DoesNotContain(manga.OtherTitles, t => t.Title == "Database Alt Title");

        var newTitle = "New Title";
        var canonicalRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var missingOldPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var targetPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        var originalPath = chapter.NotUpscaledFullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("Old Title", "Chapter 1", "1")
        );
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("Database Alt Title", "Chapter 1", "1"),
            ValidUpscalerJson
        );

        var realMetadata = CreateRealMetadataHandling();
        var changer = CreateMetadataChanger(new GenericFileSystem(), realMetadata);

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, missingOldPath);

        // Assert
        Assert.False(File.Exists(missingOldPath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(canonicalRelative, chapter.RelativePath);
        ComicInfoReadResult targetMetadata = await realMetadata.ReadComicInfoAsync(targetPath);
        Assert.True(targetMetadata.HasComicInfo);
        Assert.Equal(newTitle, targetMetadata.Metadata.Series);
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WhenSourceMissingAndTargetUnverified_PreservesTargetAndEnqueuesIntegrityRecovery()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var newTitle = "New Title";
        var canonicalRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var missingOldPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var targetPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            targetPath,
            "adopted-target",
            TestContext.Current.CancellationToken
        );
        // The original is missing too, so the target cannot be verified as this chapter's archive.
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, missingOldPath);

        // Assert
        Assert.False(File.Exists(missingOldPath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "adopted-target",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(canonicalRelative, chapter.RelativePath);
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
        Assert.False(chapter.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WhenIntegrityCheckAlreadyPending_DoesNotEnqueueDuplicate()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        _dbContext.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new LibraryIntegrityCheckTask(library),
                Status = PersistedTaskStatus.Pending,
                Order = 1,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var newTitle = "New Title";
        var canonicalRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var sourcePath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var targetPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        var originalPath = chapter.NotUpscaledFullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            originalPath,
            "original",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            sourcePath,
            "stale-source-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            targetPath,
            "adopted-target-bytes",
            TestContext.Current.CancellationToken
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, sourcePath);

        // Assert
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(null)]
    [InlineData("")]
    public async Task ApplyMangaTitleToUpscaled_WithNullOrEmptyUpscaledLibraryPath_ShouldThrowInvalidOperationException(
        string? upscaledLibraryPath
    )
    {
        var library = CreateTestLibrary();
        library.UpscaledLibraryPath = upscaledLibraryPath;
        var manga = CreateTestManga(library, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _metadataChanger.ApplyMangaTitleToUpscaledAsync(chapter, "New Title", "chapter.cbz")
        );

        Assert.Contains("Upscaled library path not set", exception.Message);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WhenConflictPreservesBoth_UpdatesRelativePathWithoutThrowing()
    {
        // Arrange
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var newTitle = "New Title";
        var canonicalRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var sourcePath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var targetPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            "stale-source-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            targetPath,
            "adopted-target-bytes",
            TestContext.Current.CancellationToken
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));

        var changer = CreateMetadataChanger(new GenericFileSystem());

        // Act (the original is missing, so the helper cannot verify and preserves both archives)
        await changer.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, sourcePath);

        // Assert
        Assert.Equal(canonicalRelative, chapter.RelativePath);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "stale-source-bytes",
            await File.ReadAllTextAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "adopted-target-bytes",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, true);

        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(canonicalRelative, reloaded!.RelativePath);

        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WhenLibraryRootsAreEqual_ThrowsAndDoesNotTouchFilesOrMetadata()
    {
        var library = CreateTestLibrary();
        library.UpscaledLibraryPath = library.NotUpscaledLibraryPath;
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        string sourcePath = Path.Combine(library.UpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            "untouched-bytes",
            TestContext.Current.CancellationToken
        );

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                _metadataChanger.ApplyMangaTitleToUpscaledAsync(chapter, "New Title", sourcePath)
        );

        Assert.Contains("same path or aliased", exception.Message);
        Assert.Equal(
            "untouched-bytes",
            await File.ReadAllTextAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        _mockFileSystem.DidNotReceive().CreateDirectory(Arg.Any<string>());
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenLibraryRootsAreAliased_ReturnsCancelledWithoutDatabaseOrFileChanges()
    {
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");
        string originalRelative = chapter.RelativePath;
        library.UpscaledLibraryPath = library.NotUpscaledLibraryPath;

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "original-bytes",
            TestContext.Current.CancellationToken
        );

        RenameResult result = await _metadataChanger.ChangeMangaTitle(
            manga,
            "New Title",
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(RenameResult.Cancelled, result);
        Assert.Equal("Original Title", manga.PrimaryTitle);
        Assert.DoesNotContain(manga.OtherTitles, t => t.Title == "Original Title");
        _dbContext.ChangeTracker.Clear();
        Chapter? reloaded = await _dbContext.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(originalRelative, reloaded!.RelativePath);
        Assert.Equal(
            "original-bytes",
            await File.ReadAllTextAsync(chapterPath, TestContext.Current.CancellationToken)
        );
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeChapterTitle_WhenLibraryRootsAreEqual_WritesOriginalOnlyAndLogsWarning()
    {
        var library = CreateTestLibrary();
        library.UpscaledLibraryPath = library.NotUpscaledLibraryPath;
        var manga = CreateTestManga(library, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string originalPath = chapter.NotUpscaledFullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(
            originalPath,
            "original-bytes",
            TestContext.Current.CancellationToken
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Test Manga", "Old", "1")));

        await _metadataChanger.ChangeChapterTitle(chapter, "New Chapter Title");

        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                originalPath,
                Arg.Is<ExtractedMetadata>(m => m.ChapterTitle == "New Chapter Title")
            );
        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("aliases the original chapter");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeChapterTitle_WhenUpscaledRootIsSymlinkToOriginalRoot_WritesOriginalOnlyAndLogsWarning()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        var library = CreateTestLibrary();
        string linkedUpscaledRoot = Path.Combine(_tempDir, "upscaled-link");
        try
        {
            Directory.CreateSymbolicLink(linkedUpscaledRoot, library.NotUpscaledLibraryPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        library.UpscaledLibraryPath = linkedUpscaledRoot;
        var manga = CreateTestManga(library, "Test Manga");
        var chapter = CreateTestChapter(manga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string originalPath = chapter.NotUpscaledFullPath;
        string upscaledPath = chapter.UpscaledFullPath!;
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(
            originalPath,
            "original-bytes",
            TestContext.Current.CancellationToken
        );
        Assert.True(File.Exists(upscaledPath));
        Assert.NotEqual(originalPath, upscaledPath);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Test Manga", "Old", "1")));

        await _metadataChanger.ChangeChapterTitle(chapter, "New Chapter Title");

        await _mockMetadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                originalPath,
                Arg.Is<ExtractedMetadata>(m => m.ChapterTitle == "New Chapter Title")
            );
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(upscaledPath, Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("aliases the original chapter");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyMangaTitleToUpscaled_WhenConflictEnqueuesRecovery_PersistsRelativePathBeforeEnqueue()
    {
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Old Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var newTitle = "New Title";
        var canonicalRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        var sourcePath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        var targetPath = Path.Combine(library.UpscaledLibraryPath!, canonicalRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            "stale-source-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            targetPath,
            "adopted-target-bytes",
            TestContext.Current.CancellationToken
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Title", "Chapter 1", "1")));

        Chapter? rowSeenByEnqueue = null;
        _mockTaskQueue
            .EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>())
            .Returns(async _ =>
            {
                rowSeenByEnqueue = await _dbContext
                    .Chapters.AsNoTracking()
                    .FirstOrDefaultAsync(
                        c => c.Id == chapter.Id,
                        TestContext.Current.CancellationToken
                    );
            });

        var changer = CreateMetadataChanger(new GenericFileSystem());

        await changer.ApplyMangaTitleToUpscaledAsync(chapter, newTitle, sourcePath);

        Assert.NotNull(rowSeenByEnqueue);
        Assert.Equal(canonicalRelative, rowSeenByEnqueue!.RelativePath);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        await _mockTaskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == library.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChangeMangaTitle_WhenPostCommitOriginalDuplicateWithRealMetadata_DeletesSourceThenUpdatesTargetMetadata()
    {
        var library = CreateTestLibrary();
        var manga = CreateTestManga(library, "Original Title");
        var chapter = CreateTestChapter(manga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddAsync(manga, TestContext.Current.CancellationToken);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string newTitle = "New Title";
        string newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        string newChapterPath = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(newChapterPath)!);
        CreateCbz(
            chapterPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("Original Title", "Chapter 1", "1")
        );
        File.Copy(chapterPath, newChapterPath);

        var fileSystem = Substitute.For<IFileSystem>();
        int targetChecks = 0;
        fileSystem.FileExists(chapterPath).Returns(true);
        fileSystem
            .FileExists(newChapterPath)
            .Returns(_ => Interlocked.Increment(ref targetChecks) > 1);
        var realMetadata = CreateRealMetadataHandling();
        var changer = CreateMetadataChanger(fileSystem, realMetadata);

        RenameResult result = await changer.ChangeMangaTitle(
            manga,
            newTitle,
            addOldToAlternative: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, manga.PrimaryTitle);
        Assert.Equal(newRelative, chapter.RelativePath);
        Assert.False(File.Exists(chapterPath));
        Assert.True(File.Exists(newChapterPath));
        ComicInfoReadResult targetMetadata = await realMetadata.ReadComicInfoAsync(newChapterPath);
        Assert.True(targetMetadata.HasComicInfo);
        Assert.Equal(newTitle, targetMetadata.Metadata.Series);
        Assert.Equal("Chapter 1", targetMetadata.Metadata.ChapterTitle);
        Assert.Equal("1", targetMetadata.Metadata.Number);
        await _mockTaskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, false);
    }

    private MangaMetadataChanger CreateMetadataChanger(
        IFileSystem fileSystem,
        IMetadataHandlingService? metadataHandling = null
    ) =>
        new(
            metadataHandling ?? _mockMetadataHandling,
            _dbContext,
            _mockDialogService,
            _mockLogger,
            _mockTaskQueue,
            fileSystem,
            _mockChapterChangedNotifier,
            _mockLocalizer
        );

    private const string ValidUpscalerJson =
        "{\"name\":\"MangaJaNai 2x\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":90}";

    private static MetadataHandlingService CreateRealMetadataHandling() =>
        new(Substitute.For<ILogger<MetadataHandlingService>>(), new GenericFileSystem());

    private static string ComicInfoXml(string? series, string? title, string? number)
    {
        var root = new XElement("ComicInfo");
        if (series is not null)
        {
            root.Add(new XElement("Series", series));
        }

        if (title is not null)
        {
            root.Add(new XElement("Title", title));
        }

        if (number is not null)
        {
            root.Add(new XElement("Number", number));
        }

        return new XDocument(root).ToString(SaveOptions.DisableFormatting);
    }

    private static void CreateCbz(
        string path,
        IReadOnlyList<string> pages,
        string? comicInfoXml,
        string? upscalerJson = null
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (string page in pages)
        {
            ZipArchiveEntry entry = archive.CreateEntry(page);
            using Stream entryStream = entry.Open();
            entryStream.Write([1, 2, 3]);
        }

        if (comicInfoXml is not null)
        {
            ZipArchiveEntry entry = archive.CreateEntry("ComicInfo.xml");
            using Stream entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(comicInfoXml));
        }

        if (upscalerJson is not null)
        {
            ZipArchiveEntry entry = archive.CreateEntry("upscaler.json");
            using Stream entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(upscalerJson));
        }
    }

    private void AssertWarningLogged(string fragment)
    {
        _mockLogger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains(fragment)),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private Library CreateTestLibrary()
    {
        var notUpscaledPath = Path.Combine(_tempDir, "not_upscaled");
        var upscaledPath = Path.Combine(_tempDir, "upscaled");

        Directory.CreateDirectory(notUpscaledPath);
        Directory.CreateDirectory(upscaledPath);

        return new Library
        {
            Id = 1,
            Name = "Test Library",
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
            OtherTitles = new List<MangaAlternativeTitle>(),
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

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
