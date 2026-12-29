using System.Collections.Concurrent;
using System.Data.Common;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MangaManagement;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MangaManagement;

public class MangaMergerTests : IAsyncDisposable
{
    private readonly ApplicationDbContext _dbContext;
    private readonly MangaMerger _mangaMerger;
    private readonly IChapterChangedNotifier _mockChapterChangedNotifier;
    private readonly IFileSystem _mockFileSystem;
    private readonly ILogger<MangaMerger> _mockLogger;
    private readonly IMangaMetadataChanger _mockMetadataChanger;
    private readonly IMetadataHandlingService _mockMetadataHandling;
    private readonly string _tempDir;
    private readonly TestDatabaseHelper.TestDbContext _testDb;

    public MangaMergerTests()
    {
        // Create SQLite in-memory database
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        // Create mocks. Original moves now run through the guarded cross-root boundary, which
        // verifies the target exists and the source is gone afterwards, so let recorded mock moves
        // perform real file moves (routing the boundary's no-overwrite 3-argument overload through
        // the recorded 2-argument call).
        _mockMetadataHandling = Substitute.For<IMetadataHandlingService>();
        _mockMetadataChanger = Substitute.For<IMangaMetadataChanger>();
        _mockLogger = Substitute.For<ILogger<MangaMerger>>();
        _mockFileSystem = Substitute.For<IFileSystem>();
        _mockChapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var realFileSystem = new GenericFileSystem();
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

                _mockFileSystem.Move(call.ArgAt<string>(0), call.ArgAt<string>(1));
            });
        _mockFileSystem
            .When(x => x.Move(Arg.Any<string>(), Arg.Any<string>()))
            .Do(call => realFileSystem.Move(call.ArgAt<string>(0), call.ArgAt<string>(1)));

        var writtenMetadata = new ConcurrentDictionary<string, ExtractedMetadata>(
            StringComparer.Ordinal
        );
        _mockMetadataHandling
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(call =>
                writtenMetadata[NormalizeMetadataPath(call.ArgAt<string>(0))] =
                    call.ArgAt<ExtractedMetadata>(1)
            );
        _mockMetadataHandling
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(call =>
                Task.FromResult(
                    writtenMetadata.TryGetValue(
                        NormalizeMetadataPath(call.ArgAt<string>(0)),
                        out ExtractedMetadata? written
                    )
                        ? new ComicInfoReadResult(true, written)
                        : default(ComicInfoReadResult)
                )
            );

        _tempDir = Path.Combine(Path.GetTempPath(), $"merger_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);

        _mangaMerger = new MangaMerger(
            _dbContext,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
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
    public async Task MergeAsync_WithValidData_ShouldMergeSuccessfully()
    {
        // Arrange
        var library = CreateTestLibrary();
        var primaryManga = CreateTestManga(library, "Primary Manga");
        var mergedManga = CreateTestManga(library, "Merged Manga");
        var chapter1 = CreateTestChapter(mergedManga, "chapter1.cbz");
        var chapter2 = CreateTestChapter(mergedManga, "chapter2.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.Chapters.AddRangeAsync(chapter1, chapter2);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create test files
        var chapter1Path = Path.Combine(library.NotUpscaledLibraryPath, chapter1.RelativePath);
        var chapter2Path = Path.Combine(library.NotUpscaledLibraryPath, chapter2.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(chapter1Path)!);
        Directory.CreateDirectory(Path.GetDirectoryName(chapter2Path)!);
        await File.WriteAllTextAsync(
            chapter1Path,
            "chapter1 content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            chapter2Path,
            "chapter2 content",
            TestContext.Current.CancellationToken
        );

        var metadata1 = new ExtractedMetadata("Merged Manga", "Chapter 1", "1");
        var metadata2 = new ExtractedMetadata("Merged Manga", "Chapter 2", "2");
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapter1Path)
            .Returns(Task.FromResult(metadata1));
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapter2Path)
            .Returns(Task.FromResult(metadata2));

        // Act
        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify chapters were transferred to primary manga
        Assert.Equal(2, primaryManga.Chapters.Count);
        Assert.Contains(chapter1, primaryManga.Chapters);
        Assert.Contains(chapter2, primaryManga.Chapters);

        // Verify merged manga was removed
        Assert.DoesNotContain(mergedManga, _dbContext.MangaSeries);

        // Verify alternative title was added
        Assert.Contains(primaryManga.OtherTitles, t => t.Title == "Merged Manga");

        // Verify file operations
        _mockFileSystem.Received(2).Move(Arg.Any<string>(), Arg.Any<string>());

        // Verify metadata updates
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataHandling
            .Received(2)
            .WriteComicInfoAsync(
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                Arg.Any<string>(),
                Arg.Is<ExtractedMetadata>(m => m.Series == "Primary Manga")
            );

        // Verify notifications
        await _mockChapterChangedNotifier.Received(2).Notify(Arg.Any<Chapter>(), false);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WhenTargetLibraryRootsAreAliased_RefusesWithoutDatabaseOrFileChanges()
    {
        var library = CreateTestLibrary();
        library.UpscaledLibraryPath = library.NotUpscaledLibraryPath;
        var primaryManga = CreateTestManga(library, "Primary Manga");
        var mergedManga = CreateTestManga(library, "Merged Manga");
        var chapter = CreateTestChapter(mergedManga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "chapter content",
            TestContext.Current.CancellationToken
        );

        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        Assert.Contains(mergedManga, _dbContext.MangaSeries);
        Assert.Empty(primaryManga.Chapters);
        Assert.False(chapter.IsUpscaled);
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WithUpscaledChapters_ShouldHandleUpscaledFiles()
    {
        // Arrange
        var library = CreateTestLibrary();
        var primaryManga = CreateTestManga(library, "Primary Manga");
        var mergedManga = CreateTestManga(library, "Merged Manga");
        var chapter = CreateTestChapter(mergedManga, "chapter1.cbz", isUpscaled: true);

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create test files
        var chapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        var upscaledChapterPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledChapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "chapter content",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            upscaledChapterPath,
            "upscaled chapter content",
            TestContext.Current.CancellationToken
        );

        var metadata = new ExtractedMetadata("Merged Manga", "Chapter 1", "1");
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapterPath)
            .Returns(Task.FromResult(metadata));

        // Act
        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify chapter was transferred
        Assert.Contains(chapter, primaryManga.Chapters);

        // Verify upscaled file was processed
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        _mockMetadataChanger
            .Received(1)
            .ApplyMangaTitleToUpscaledAsync(
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                chapter,
                "Primary Manga",
                upscaledChapterPath,
                Arg.Any<OriginalArchiveIndex?>(),
                Arg.Any<LibraryMutationBatch?>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WithMissingFiles_ShouldSkipMissingAndContinue()
    {
        // Arrange
        var library = CreateTestLibrary();
        var primaryManga = CreateTestManga(library, "Primary Manga");
        var mergedManga = CreateTestManga(library, "Merged Manga");
        var chapter1 = CreateTestChapter(mergedManga, "chapter1.cbz"); // Missing file
        var chapter2 = CreateTestChapter(mergedManga, "chapter2.cbz"); // Exists

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.Chapters.AddRangeAsync(chapter1, chapter2);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Only create file for chapter2
        var chapter2Path = Path.Combine(library.NotUpscaledLibraryPath, chapter2.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(chapter2Path)!);
        await File.WriteAllTextAsync(
            chapter2Path,
            "chapter2 content",
            TestContext.Current.CancellationToken
        );

        var metadata2 = new ExtractedMetadata("Merged Manga", "Chapter 2", "2");
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(chapter2Path)
            .Returns(Task.FromResult(metadata2));

        // Act
        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify warning was logged for missing chapter
        _mockLogger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("does not exist")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );

        // Verify merged manga was NOT removed (since not all chapters could be moved)
        Assert.Contains(mergedManga, _dbContext.MangaSeries);

        // Verify no chapters were transferred (since not all could be moved)
        Assert.Empty(primaryManga.Chapters);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WithExistingTargetFiles_ShouldSkipConflicting()
    {
        // Arrange
        var library = CreateTestLibrary();
        var primaryManga = CreateTestManga(library, "Primary Manga");
        var mergedManga = CreateTestManga(library, "Merged Manga");
        var chapter = CreateTestChapter(mergedManga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create source file
        var sourcePath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            "chapter content",
            TestContext.Current.CancellationToken
        );

        // Create conflicting target file
        var targetPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            "Primary Manga",
            "chapter1.cbz"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            targetPath,
            "existing content",
            TestContext.Current.CancellationToken
        );

        var metadata = new ExtractedMetadata("Merged Manga", "Chapter 1", "1");
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(metadata));

        // Act
        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify warning was logged for conflicting file (this confirms conflict was detected)
        _mockLogger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("already exists")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );

        // Note: Not asserting manga existence since path escaping might affect the exact target path
        // The key assertion is that the warning was logged, proving conflict detection works

        // Verify no file moves occurred due to the conflict
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WithNoChaptersToMove_ShouldTransferTitlesOnly()
    {
        // Arrange
        var library = CreateTestLibrary();
        var primaryManga = CreateTestManga(library, "Primary Manga");
        var mergedManga = CreateTestManga(library, "Merged Manga");

        // Add alternative title to merged manga
        mergedManga.OtherTitles.Add(
            new MangaAlternativeTitle
            {
                Title = "Alternative Title",
                Manga = mergedManga,
                MangaId = mergedManga.Id,
            }
        );

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify merged manga was removed
        Assert.DoesNotContain(mergedManga, _dbContext.MangaSeries);

        // Verify titles were transferred
        Assert.Contains(primaryManga.OtherTitles, t => t.Title == "Merged Manga");
        Assert.Contains(primaryManga.OtherTitles, t => t.Title == "Alternative Title");

        // Verify no file operations occurred
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WithDuplicateTitles_ShouldAvoidDuplicates()
    {
        // Arrange
        var library = CreateTestLibrary();
        var primaryManga = CreateTestManga(library, "Primary Manga");
        var mergedManga = CreateTestManga(library, "Merged Manga"); // Different title to avoid unique constraint

        // Add existing alternative title to primary manga
        primaryManga.OtherTitles.Add(
            new MangaAlternativeTitle
            {
                Title = "Primary Existing Title",
                Manga = primaryManga,
                MangaId = primaryManga.Id,
            }
        );

        // Add different alternative title to merged manga (to avoid unique constraint)
        mergedManga.OtherTitles.Add(
            new MangaAlternativeTitle
            {
                Title = "Merged Existing Title",
                Manga = mergedManga,
                MangaId = mergedManga.Id,
            }
        );

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify merged manga was removed
        Assert.DoesNotContain(mergedManga, _dbContext.MangaSeries);

        // Verify no duplicate titles were added (primary should keep its existing title, merged should add its title)
        var primaryExistingTitleCount = primaryManga.OtherTitles.Count(t =>
            t.Title == "Primary Existing Title"
        );
        Assert.Equal(1, primaryExistingTitleCount);

        // Verify merged manga's title was transferred to primary
        var mergedTitleCount = primaryManga.OtherTitles.Count(t =>
            t.Title == "Merged Existing Title"
        );
        Assert.Equal(1, mergedTitleCount);

        // Verify primary title wasn't added as alternative (same as primary)
        Assert.DoesNotContain(primaryManga.OtherTitles, t => t.Title == "Primary Manga");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WithNullLibrary_ShouldLogErrorAndReturn()
    {
        // Arrange
        var primaryManga = new Manga
        {
            Id = 1,
            PrimaryTitle = "Primary Manga",
            Library = null!, // Null library - this should cause the service to log an error
            OtherTitles = new List<MangaAlternativeTitle>(),
            Chapters = new List<Chapter>(),
        };

        var mergedManga = CreateTestManga(CreateTestLibrary(), "Merged Manga");

        // Only save the valid manga with library to avoid foreign key constraint violations
        await _dbContext.MangaSeries.AddAsync(mergedManga, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify error was logged
        _mockLogger
            .Received()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("must have an associated library")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );

        // Verify no operations occurred
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WhenSourceAndPrimaryLibrariesCrossAliasRoots_RefusesWithoutDatabaseOrFileChanges()
    {
        var primaryLibrary = CreateTestLibrary();
        var sourceLibrary = new Library
        {
            Id = TestIds.Next(),
            Name = "Source Library",
            // Equal not-upscaled root across the two libraries: originals could move onto themselves.
            NotUpscaledLibraryPath = primaryLibrary.NotUpscaledLibraryPath,
            UpscaledLibraryPath = primaryLibrary.UpscaledLibraryPath,
        };
        var primaryManga = CreateTestManga(primaryLibrary, "Primary Manga");
        var mergedManga = CreateTestManga(sourceLibrary, "Merged Manga");
        var chapter = CreateTestChapter(mergedManga, "chapter1.cbz");

        await _dbContext.Libraries.AddRangeAsync(primaryLibrary, sourceLibrary);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.Chapters.AddAsync(chapter, TestContext.Current.CancellationToken);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string chapterPath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(chapterPath)!);
        await File.WriteAllTextAsync(
            chapterPath,
            "chapter content",
            TestContext.Current.CancellationToken
        );
        string originalRelative = chapter.RelativePath;

        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        Assert.Contains(mergedManga, _dbContext.MangaSeries);
        Assert.Equal(mergedManga.Id, chapter.MangaId);
        Assert.Equal(originalRelative, chapter.RelativePath);
        Assert.Equal(
            "chapter content",
            await File.ReadAllTextAsync(chapterPath, TestContext.Current.CancellationToken)
        );
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WhenTargetPathIsInternalSymlinkToAnotherChapterOriginal_RefusesAndPreservesFiles()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        var library = CreateTestLibrary();
        var primaryManga = CreateTestManga(library, "Primary Manga");
        var mergedManga = CreateTestManga(library, "Merged Manga");
        var existingPrimaryChapter = CreateTestChapter(primaryManga, "existing.cbz");
        var chapter = CreateTestChapter(mergedManga, "chapter1.cbz");

        await _dbContext.Libraries.AddAsync(library, TestContext.Current.CancellationToken);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.Chapters.AddRangeAsync(existingPrimaryChapter, chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string existingOriginalPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            existingPrimaryChapter.RelativePath
        );
        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string targetPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            "Primary Manga",
            chapter.FileName
        );
        Directory.CreateDirectory(Path.GetDirectoryName(existingOriginalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            existingOriginalPath,
            "existing-primary-original",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            sourcePath,
            "source-chapter-content",
            TestContext.Current.CancellationToken
        );
        try
        {
            // An internal symlink at the planned target resolving to another chapter's original.
            File.CreateSymbolicLink(targetPath, existingOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        await _mangaMerger.MergeAsync(
            primaryManga,
            [mergedManga],
            TestContext.Current.CancellationToken
        );

        Assert.Contains(mergedManga, _dbContext.MangaSeries);
        Assert.Equal(mergedManga.Id, chapter.MangaId);
        Assert.Equal(
            "existing-primary-original",
            await File.ReadAllTextAsync(existingOriginalPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "source-chapter-content",
            await File.ReadAllTextAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockMetadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeAsync_WhenCrossLibraryUpscaledSourceExists_RelocatesToPrimaryCanonicalPathAndUpdatesSeries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library primaryLibrary = CreateNamedLibrary("primary_merge_library");
        Library sourceLibrary = CreateNamedLibrary("source_merge_library");
        Manga primaryManga = CreateTestManga(primaryLibrary, "Primary Manga");
        Manga mergedManga = CreateTestManga(sourceLibrary, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz", isUpscaled: true);
        mergedManga.Chapters.Add(chapter);

        await _dbContext.Libraries.AddRangeAsync([primaryLibrary, sourceLibrary], ct);
        await _dbContext.MangaSeries.AddRangeAsync([primaryManga, mergedManga], ct);
        await _dbContext.SaveChangesAsync(ct);

        string sourceOriginal = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        CreateCbz(sourceOriginal, ["001.png"], ComicInfoXml("Merged Manga", "Chapter 1", "1"));
        string sourceUpscaled = Path.Combine(
            sourceLibrary.UpscaledLibraryPath!,
            chapter.RelativePath
        );
        CreateCbz(sourceUpscaled, ["001.png"], ComicInfoXml("Merged Manga", "Chapter 1", "2"));
        string expectedOriginal = Path.Combine(
            primaryLibrary.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
        );
        string expectedUpscaled = Path.Combine(
            primaryLibrary.UpscaledLibraryPath!,
            ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
        );

        var realMetadataHandling = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        var realMetadataChanger = new MangaMetadataChanger(
            realMetadataHandling,
            _dbContext,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
        var merger = new MangaMerger(
            _dbContext,
            realMetadataHandling,
            realMetadataChanger,
            _mockLogger,
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        Assert.False(File.Exists(sourceOriginal));
        Assert.True(File.Exists(expectedOriginal));
        Assert.False(File.Exists(sourceUpscaled));
        Assert.True(File.Exists(expectedUpscaled));
        ComicInfoReadResult movedMetadata = await realMetadataHandling.ReadComicInfoAsync(
            expectedUpscaled
        );
        Assert.True(movedMetadata.HasComicInfo);
        Assert.Equal("Primary Manga", movedMetadata.Metadata.Series);
        await _mockChapterChangedNotifier.Received(1).Notify(chapter, false);
        _mockLogger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenMutationAdvancesDuringPlanningIndexLoad_RunsOutsideGateRetriesAndMerges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateTestLibrary();
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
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
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        });
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.AddRange(primaryManga, mergedManga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath, targetRelative);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        interceptor.Enabled = true;
        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        Assert.Equal(2, interceptor.Count);
        Assert.True(
            competingBatchAcquired,
            "the planning index load must run outside the exclusive library mutation gate so a concurrent gated writer is not blocked"
        );
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(Directory.Exists(targetDirectory));
        Assert.Equal(primaryManga.Id, chapter.MangaId);
        Assert.Equal(targetRelative, chapter.RelativePath);
        Assert.Contains(primaryManga.OtherTitles, title => title.Title == "Merged Manga");
        Assert.True(
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath) > beforeNotUpscaled
        );
        Assert.True(MutationGateTestSupport.Version(library.UpscaledLibraryPath) > beforeUpscaled);
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == mergedManga.Id, ct));
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == primaryManga.Id, ct));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenEveryPlanningIndexLoadAdvancesMutation_FailsClosedWithoutMergingOrCreatingTargetDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateTestLibrary();
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        bool competingBatchAcquired = true;
        bool fallbackBlockedWriter = false;
        int interceptorCalls = 0;
        var interceptor = new IndexLoadCountInterceptor(() =>
        {
            int call = Interlocked.Increment(ref interceptorCalls);
            LibraryMutationBatch? competing = LibraryArchiveMutationGate.TryAcquireBatch(roots);
            if (call <= OriginalArchiveProtectionPreflight.MaxLoadAttempts)
            {
                competingBatchAcquired &= competing is not null;
            }
            else
            {
                fallbackBlockedWriter = competing is null;
            }
            competing?.Dispose();
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        });
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.AddRange(primaryManga, mergedManga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
        );
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        interceptor.Enabled = true;
        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1, interceptor.Count);
        Assert.True(
            competingBatchAcquired,
            "every optimistic planning index load retry must run outside the exclusive library mutation gate so a concurrent gated writer is not blocked"
        );
        Assert.True(
            fallbackBlockedWriter,
            "the shared read-lease fallback must block gated writers while reloading the index"
        );
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.False(Directory.Exists(targetDirectory));
        Assert.Equal(mergedManga.Id, chapter.MangaId);
        Assert.Equal(Path.Combine("Merged Manga", "chapter1.cbz"), chapter.RelativePath);
        Assert.Equal(
            beforeNotUpscaled + OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        _mockLogger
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
        await _mockMetadataHandling
            .DidNotReceive()
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>());
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == mergedManga.Id, ct));
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == primaryManga.Id, ct));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenTargetFileAppearsDuringFirstIndexLoad_RetriesAndSkipsConflictWithoutMoving()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Probe Merge Library");
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        string targetPath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            ChapterArchivePath.Relative("Primary Manga", "chapter1.cbz")
        );
        int triggered = 0;
        var interceptor = new IndexLoadCountInterceptor();
        interceptor.BeforeIndexLoad = () =>
        {
            if (Interlocked.Exchange(ref triggered, 1) != 0)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.WriteAllText(targetPath, "blocking-target");
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        };
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.AddRange(primaryManga, mergedManga);
        await db.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));
        MangaMerger merger = new(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        interceptor.Enabled = true;
        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        Assert.Equal(2, interceptor.Count);
        Assert.Equal(1, triggered);
        Assert.True(File.Exists(sourcePath));
        Assert.Equal("chapter content", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.True(File.Exists(targetPath));
        Assert.Equal("blocking-target", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal(mergedManga.Id, chapter.MangaId);
        Assert.Equal(Path.Combine("Merged Manga", "chapter1.cbz"), chapter.RelativePath);
        Assert.Contains(mergedManga, db.MangaSeries);
        _mockFileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _mockMetadataHandling
            .DidNotReceive()
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>());
        _mockLogger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("already exists", StringComparison.Ordinal)
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenSourceTitleAndChapterPathChangeDuringFirstIndexLoad_RefreshesRowsAndMerges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Refresh Merge Library");
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        const string newSourceTitle = "Refreshed Source";
        int mergedMangaId = 0;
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
            Manga sourceRow = update.MangaSeries.Single(m => m.Id == mergedMangaId);
            Chapter chapterRow = update.Chapters.Single(c => c.Id == chapterId);
            Directory.CreateDirectory(Path.GetDirectoryName(newSourcePath)!);
            if (File.Exists(oldSourcePath))
            {
                File.Move(oldSourcePath, newSourcePath);
            }

            sourceRow.PrimaryTitle = newSourceTitle;
            chapterRow.RelativePath = Path.Combine(newSourceTitle, chapterRow.FileName);
            update.SaveChanges();
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        };
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Original Source");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.AddRange(primaryManga, mergedManga);
        await db.SaveChangesAsync(ct);
        mergedMangaId = mergedManga.Id;
        chapterId = chapter.Id;

        oldSourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        newSourcePath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            Path.Combine(newSourceTitle, chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(oldSourcePath)!);
        await File.WriteAllTextAsync(oldSourcePath, "chapter content", ct);
        Directory.CreateDirectory(Path.GetDirectoryName(newSourcePath)!);
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(newSourcePath)!, "stray.txt"),
            "stray",
            ct
        );
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath!, targetRelative);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata(newSourceTitle, "Chapter 1", "1")));
        MangaMerger merger = new(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        interceptor.Enabled = true;
        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        Assert.Equal(2, interceptor.Count);
        Assert.Equal(1, triggered);
        Assert.False(File.Exists(oldSourcePath));
        Assert.False(File.Exists(newSourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(primaryManga.Id, chapter.MangaId);
        Assert.Equal(targetRelative, chapter.RelativePath);
        Assert.Contains(primaryManga.OtherTitles, title => title.Title == newSourceTitle);
        Assert.DoesNotContain(primaryManga.OtherTitles, title => title.Title == "Original Source");
        _mockLogger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == mergedMangaId, ct));
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == primaryManga.Id, ct));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenOneSourceLibraryIndexStaysStale_SkipsOnlyThatSourceAndMergesOthers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library primaryLibrary = CreateNamedLibrary("Stale Source Primary");
        Library badSourceLibrary = CreateNamedLibrary("Stale Source Bad");
        string?[] badRoots =
        [
            badSourceLibrary.NotUpscaledLibraryPath,
            badSourceLibrary.UpscaledLibraryPath,
        ];
        int indexLoads = 0;
        var interceptor = new IndexLoadCountInterceptor(() =>
        {
            if (Interlocked.Increment(ref indexLoads) % 2 == 0)
            {
                LibraryArchiveMutationGate.MarkLibraryMutated(badRoots);
            }
        });
        interceptor.Enabled = false;
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga primaryManga = CreateTestManga(primaryLibrary, "Primary Manga");
        Manga healthySource = CreateTestManga(primaryLibrary, "Healthy Source");
        Manga badSource = CreateTestManga(badSourceLibrary, "Bad Source");
        Chapter healthyChapter = CreateTestChapter(healthySource, "chapter1.cbz");
        Chapter badChapter = CreateTestChapter(badSource, "chapter2.cbz");
        healthySource.Chapters.Add(healthyChapter);
        badSource.Chapters.Add(badChapter);
        db.Libraries.AddRange(primaryLibrary, badSourceLibrary);
        db.MangaSeries.AddRange(primaryManga, healthySource, badSource);
        await db.SaveChangesAsync(ct);

        string healthySourcePath = Path.Combine(
            primaryLibrary.NotUpscaledLibraryPath!,
            healthyChapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(healthySourcePath)!);
        await File.WriteAllTextAsync(healthySourcePath, "healthy content", ct);
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(healthySourcePath)!, "stray.txt"),
            "stray",
            ct
        );
        string badSourcePath = Path.Combine(
            badSourceLibrary.NotUpscaledLibraryPath!,
            badChapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(badSourcePath)!);
        await File.WriteAllTextAsync(badSourcePath, "bad source content", ct);
        string targetPath = Path.Combine(
            primaryLibrary.NotUpscaledLibraryPath!,
            ChapterArchivePath.Relative("Primary Manga", healthyChapter.FileName)
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Healthy Source", "Chapter 1", "1")));
        MangaMerger merger = new(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        interceptor.Enabled = true;
        await merger.MergeAsync(primaryManga, [healthySource, badSource], ct);

        Assert.Equal((OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1) * 2 + 1, indexLoads);
        Assert.False(File.Exists(healthySourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(primaryManga.Id, healthyChapter.MangaId);
        Assert.Equal(
            Path.Combine("Primary Manga", healthyChapter.FileName),
            healthyChapter.RelativePath
        );
        Assert.True(File.Exists(badSourcePath));
        Assert.Equal("bad source content", await File.ReadAllTextAsync(badSourcePath, ct));
        Assert.Equal(badSource.Id, badChapter.MangaId);
        Assert.Equal(Path.Combine("Bad Source", badChapter.FileName), badChapter.RelativePath);
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == healthySource.Id, ct));
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == badSource.Id, ct));
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == primaryManga.Id, ct));
        _mockLogger
            .Received()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("Bad Source", StringComparison.Ordinal)
                    && o.ToString()!.Contains(LibraryMutationStamp.StaleLibraryMutationReason)
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(primaryLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(primaryLibrary.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(badSourceLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(badSourceLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhilePrimaryLibraryGateIsHeld_WaitsBeforeDirectoryCreationAndPublishesVersions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = CreateTestLibrary();
        var primaryManga = CreateTestManga(library, "Primary Manga");
        var mergedManga = CreateTestManga(library, "Merged Manga");
        var chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await _dbContext.Libraries.AddAsync(library, ct);
        await _dbContext.MangaSeries.AddRangeAsync(primaryManga, mergedManga);
        await _dbContext.SaveChangesAsync(ct);

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        var metadata = new ExtractedMetadata("Merged Manga", "Chapter 1", "1");
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(metadata));

        string targetPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
        );
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task mergeTask;
        try
        {
            mergeTask = Task.Run(
                () => _mangaMerger.MergeAsync(primaryManga, [mergedManga], ct),
                ct
            );
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath!, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(mergeTask.IsCompleted);
            Assert.False(Directory.Exists(targetDirectory));
            Assert.False(File.Exists(targetPath));
            Assert.True(File.Exists(sourcePath));
            Assert.Equal(
                beforeNotUpscaled,
                MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
            );
            Assert.Equal(
                beforeUpscaled,
                MutationGateTestSupport.Version(library.UpscaledLibraryPath)
            );
        }
        finally
        {
            holder.Dispose();
        }

        await mergeTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(Directory.Exists(targetDirectory));
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.DoesNotContain(mergedManga, _dbContext.MangaSeries);
        Assert.True(
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath) > beforeNotUpscaled
        );
        Assert.True(MutationGateTestSupport.Version(library.UpscaledLibraryPath) > beforeUpscaled);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhileLoaderLoadsAfterDatabaseCommit_InvalidatesCapturedSnapshotAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateTestLibrary();
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath, targetRelative);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        var observer = new LibraryTransactionGapObserver(database, () => library);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            observer
        );
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        Chapter trackedChapter = trackedMerged.Chapters.Single();
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        OriginalArchiveIndex gapSnapshot = Assert.Single(observer.Snapshots, snapshot =>
            snapshot.Entries.Any(entry =>
                entry.ChapterId == trackedChapter.Id && PathsEqual(entry.Path, targetPath)
            )
        );
        GraphVersionAssertions.AssertSnapshotStale(gapSnapshot, targetPath);
        Assert.True(
            MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            ) > versionBefore
        );
        await GraphVersionAssertions.AssertFreshIndexConsistentAsync(
            database,
            library,
            fresh =>
                fresh.Entries.Any(entry =>
                    entry.ChapterId == trackedChapter.Id && PathsEqual(entry.Path, targetPath)
                ),
            ct
        );
        Assert.Equal(targetRelative, trackedChapter.RelativePath);
        Assert.Equal(trackedPrimary.Id, trackedChapter.MangaId);
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenDatabaseTransactionFails_RollsBackWithoutPublishingMutationVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateTestLibrary();
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        var writeFailureInterceptor = new ThrowingWriteCommandInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            writeFailureInterceptor
        );
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        Chapter trackedChapter = trackedMerged.Chapters.Single();
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );

        Exception thrown = await Assert.ThrowsAnyAsync<Exception>(() =>
            merger.MergeAsync(trackedPrimary, [trackedMerged], ct)
        );

        Assert.True(
            writeFailureInterceptor.WriteAttempts > 0,
            "The injected write interceptor must have observed the merge write attempt."
        );
        Assert.Contains(
            "injected merge database failure",
            thrown.ToString(),
            StringComparison.Ordinal
        );
        Assert.Equal(
            versionBefore,
            MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.True(File.Exists(sourcePath));
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == trackedChapter.Id, ct);
        Assert.Equal(trackedMerged.Id, stored.MangaId);
        Assert.Equal(chapter.RelativePath, stored.RelativePath);
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == trackedMerged.Id, ct));
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.All(db.ChangeTracker.Entries(), entry =>
            Assert.True(
                entry.State is EntityState.Unchanged or EntityState.Detached,
                $"unexpected {entry.State} entry for {entry.Metadata.ClrType.Name}"
            )
        );
        Assert.Equal(trackedMerged.Id, trackedChapter.MangaId);
        Assert.Equal(chapter.RelativePath, trackedChapter.RelativePath);
        Assert.Equal(trackedMerged, trackedChapter.Manga);
    }

    [Theory]
    [InlineData("chapter-rename")]
    [InlineData("chapter-delete")]
    [InlineData("source-title")]
    [InlineData("source-delete")]
    [InlineData("primary-delete")]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenFreshRowChangesAfterPlanning_RefusesWithoutFileDatabaseOrVersionChanges(
        string mutation
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary($"Commit Guard {mutation}");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath!, targetRelative);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );
        merger.BeforeDatabaseMutationForTests = async token =>
        {
            await using ApplicationDbContext update = await database.CreateContextAsync(token);
            Manga primaryRow = await update.MangaSeries.SingleAsync(
                m => m.Id == trackedPrimary.Id,
                token
            );
            Manga sourceRow = await update.MangaSeries.SingleAsync(
                m => m.Id == trackedMerged.Id,
                token
            );
            Chapter chapterRow = await update.Chapters.SingleAsync(c => c.Id == chapter.Id, token);
            switch (mutation)
            {
                case "chapter-rename":
                    chapterRow.RelativePath = Path.Combine("Merged Manga", "renamed.cbz");
                    break;
                case "chapter-delete":
                    update.Chapters.Remove(chapterRow);
                    break;
                case "source-title":
                    sourceRow.PrimaryTitle = "Renamed Source";
                    break;
                case "source-delete":
                    update.MangaSeries.Remove(sourceRow);
                    break;
                case "primary-delete":
                    update.MangaSeries.Remove(primaryRow);
                    break;
                default:
                    throw new InvalidOperationException($"unknown mutation {mutation}");
            }

            await update.SaveChangesAsync(token);
        };
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            merger.MergeAsync(trackedPrimary, [trackedMerged], ct)
        );
        Assert.Contains(
            "database row changed after planning",
            thrown.Message,
            StringComparison.Ordinal
        );

        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(
            versionBefore,
            MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            )
        );
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.All(db.ChangeTracker.Entries(), entry =>
            Assert.True(
                entry.State is EntityState.Unchanged or EntityState.Detached,
                $"unexpected {entry.State} entry for {entry.Metadata.ClrType.Name}"
            )
        );
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.False(
            await verify.MangaAlternativeTitles.AnyAsync(
                t => t.MangaId == primaryManga.Id && t.Title == "Merged Manga",
                ct
            )
        );
        Assert.False(
            await verify.Chapters.AnyAsync(
                c => c.Id == chapter.Id && c.RelativePath == targetRelative,
                ct
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenParticipantMangaHasActiveDeletionMarker_RefusesCommitWithoutFileChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Deletion Marker Guard");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath!, targetRelative);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        // An in-memory deletion marker owns the source manga: the commit revalidation must
        // refuse the merge while the deletion is in progress, before any row or file changes.
        DeletionMarkerService markers = new();
        markers.MarkMangaForDeletion(1, mergedManga.Id, library.Id);

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute(),
            deletionMarkers: markers
        );
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            merger.MergeAsync(trackedPrimary, [trackedMerged], ct)
        );
        Assert.Contains(
            "a deletion is in progress for the merge target or one of its participants",
            thrown.Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "database row changed after planning",
            thrown.Message,
            StringComparison.Ordinal
        );

        // Nothing moved or changed: the deletion flow still owns the source files and rows.
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(
            versionBefore,
            MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            )
        );
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.False(
            await verify.MangaAlternativeTitles.AnyAsync(
                t => t.MangaId == primaryManga.Id && t.Title == "Merged Manga",
                ct
            )
        );
        Assert.True(
            await verify.Chapters.AnyAsync(
                c => c.Id == chapter.Id && c.MangaId == mergedManga.Id,
                ct
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_Success_UpdatesCallerGraphAndLeavesTrackerClean()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Clean Success");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        mergedManga.OtherTitles.Add(
            new MangaAlternativeTitle { Title = "Alt From Source", Manga = mergedManga }
        );
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath!, targetRelative);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedSource = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        Chapter trackedChapter = trackedSource.Chapters.Single();
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(trackedPrimary, [trackedSource], ct);

        Assert.Contains(trackedChapter, trackedPrimary.Chapters);
        Assert.Equal(trackedPrimary.Id, trackedChapter.MangaId);
        Assert.Equal(targetRelative, trackedChapter.RelativePath);
        Assert.Equal(trackedPrimary, trackedChapter.Manga);
        Assert.Empty(trackedSource.Chapters);
        Assert.Empty(trackedSource.OtherTitles);
        Assert.Equal(EntityState.Detached, db.Entry(trackedSource).State);
        Assert.Contains(trackedPrimary.OtherTitles, t => t.Title == "Merged Manga");
        Assert.Contains(trackedPrimary.OtherTitles, t => t.Title == "Alt From Source");
        Assert.All(trackedPrimary.OtherTitles, title =>
        {
            Assert.Equal(trackedPrimary.Id, title.MangaId);
            Assert.Equal(trackedPrimary, title.Manga);
            Assert.Equal(EntityState.Unchanged, db.Entry(title).State);
        });
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedPrimary).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.All(db.ChangeTracker.Entries(), entry =>
            Assert.True(
                entry.State is EntityState.Unchanged or EntityState.Detached,
                $"unexpected {entry.State} entry for {entry.Metadata.ClrType.Name}"
            )
        );
        Assert.True(File.Exists(targetPath));

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.Equal(
            trackedPrimary
                .OtherTitles.Select(title => title.Title)
                .OrderBy(t => t, StringComparer.Ordinal),
            (
                await verify
                    .MangaAlternativeTitles.Where(title => title.MangaId == trackedPrimary.Id)
                    .Select(title => title.Title)
                    .ToListAsync(ct)
            ).OrderBy(t => t, StringComparer.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenPostCommitReadBackFails_KeepsCommittedMergeAndPublishesVersionBeforeReadBack()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Post Commit Failure");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        mergedManga.OtherTitles.Add(
            new MangaAlternativeTitle { Title = "Alt From Source", Manga = mergedManga }
        );
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath!, targetRelative);
        string targetSeriesDirectory = Path.GetDirectoryName(targetPath)!;
        // Pre-create both target directories so no earlier directory-creation publication lands
        // between the baseline and the merge commit's own publication.
        Directory.CreateDirectory(targetSeriesDirectory);
        Directory.CreateDirectory(
            Path.Combine(library.UpscaledLibraryPath!, Path.GetFileName(targetSeriesDirectory))
        );
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        Chapter trackedChapter = trackedMerged.Chapters.Single();
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );
        long versionBefore = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long versionAtReadBackFailure = -1;
        merger.AfterDatabaseCommitForTests = _ =>
        {
            versionAtReadBackFailure = MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath
            );
            return Task.FromException(
                new OperationCanceledException("injected post-commit read-back cancellation")
            );
        };

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        Assert.Equal(versionBefore + 1, versionAtReadBackFailure);
        Assert.True(
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
                > versionAtReadBackFailure
        );
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(trackedPrimary.Id, trackedChapter.MangaId);
        Assert.Equal(targetRelative, trackedChapter.RelativePath);
        Assert.Equal(trackedPrimary, trackedChapter.Manga);
        Assert.Contains(trackedChapter, trackedPrimary.Chapters);
        Assert.Empty(trackedMerged.Chapters);
        Assert.Empty(trackedMerged.OtherTitles);
        Assert.Equal(EntityState.Detached, db.Entry(trackedMerged).State);
        Assert.Contains(trackedPrimary.OtherTitles, title => title.Title == "Merged Manga");
        Assert.Contains(trackedPrimary.OtherTitles, title => title.Title == "Alt From Source");
        Assert.All(trackedPrimary.OtherTitles, title =>
        {
            Assert.Equal(trackedPrimary.Id, title.MangaId);
            Assert.Equal(trackedPrimary, title.Manga);
            Assert.Equal(EntityState.Unchanged, db.Entry(title).State);
        });
        Assert.All(db.ChangeTracker.Entries(), entry =>
            Assert.True(
                entry.State is EntityState.Unchanged or EntityState.Detached,
                $"unexpected {entry.State} entry for {entry.Metadata.ClrType.Name}"
            )
        );
        Assert.False(db.ChangeTracker.HasChanges());

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == mergedManga.Id, ct));
        Chapter storedChapter = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(primaryManga.Id, storedChapter.MangaId);
        Assert.Equal(targetRelative, storedChapter.RelativePath);
        Assert.True(
            await verify.MangaAlternativeTitles.AnyAsync(
                t => t.MangaId == primaryManga.Id && t.Title == "Merged Manga",
                ct
            )
        );
        Assert.True(
            await verify.MangaAlternativeTitles.AnyAsync(
                t => t.MangaId == primaryManga.Id && t.Title == "Alt From Source",
                ct
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WithPendingEditOnPrimaryAndMovedChapter_PreservesThemAndMapsCommittedFieldsCleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Pending Same Entity");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath!, targetRelative);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        Chapter trackedChapter = trackedMerged.Chapters.Single();
        trackedPrimary.Author = "Pending Primary Author";
        trackedChapter.IsUpscaled = true;
        Assert.Equal(EntityState.Modified, db.Entry(trackedPrimary).State);
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        Assert.Equal(EntityState.Modified, db.Entry(trackedPrimary).State);
        Assert.Equal("Pending Primary Author", trackedPrimary.Author);
        Assert.False(db.Entry(trackedPrimary).Property(m => m.PrimaryTitle).IsModified);
        Assert.False(db.Entry(trackedPrimary).Property(m => m.LibraryId).IsModified);
        Assert.False(db.Entry(trackedPrimary).Property(m => m.ModifiedAt).IsModified);
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        Assert.True(trackedChapter.IsUpscaled);
        Assert.Equal(trackedPrimary.Id, trackedChapter.MangaId);
        Assert.Equal(targetRelative, trackedChapter.RelativePath);
        Assert.False(db.Entry(trackedChapter).Property(c => c.MangaId).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.RelativePath).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.ModifiedAt).IsModified);
        Assert.True(File.Exists(targetPath));
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga storedPrimary = await verify.MangaSeries.SingleAsync(
            m => m.Id == primaryManga.Id,
            ct
        );
        Assert.Null(storedPrimary.Author);
        Chapter storedChapter = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(primaryManga.Id, storedChapter.MangaId);
        Assert.Equal(targetRelative, storedChapter.RelativePath);
        Assert.False(storedChapter.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WithUnrelatedPendingTrackedEdit_DoesNotFlushItAndStillCommitsMerge()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Pending Edit");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Manga unrelatedManga = CreateTestManga(library, "Unrelated Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga, unrelatedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath!, targetRelative);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        Manga trackedUnrelated = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == unrelatedManga.Id, ct);
        trackedUnrelated.Author = "Pending Edit Author";
        Assert.True(db.ChangeTracker.HasChanges());
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        Assert.Equal(EntityState.Modified, db.Entry(trackedUnrelated).State);
        Assert.Equal("Pending Edit Author", trackedUnrelated.Author);
        Assert.True(File.Exists(targetPath));
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Manga storedUnrelated = await verify.MangaSeries.SingleAsync(
            m => m.Id == unrelatedManga.Id,
            ct
        );
        Assert.Null(storedUnrelated.Author);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == mergedManga.Id, ct));
        Chapter storedChapter = await verify.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(primaryManga.Id, storedChapter.MangaId);
        Assert.Equal(targetRelative, storedChapter.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WithPendingAddedPrimaryAltTitleMatchingTransferredTitle_ReconcilesWithoutDuplicateKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Pending Alt");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        var pendingMatched = new MangaAlternativeTitle
        {
            Title = "Merged Manga",
            MangaId = trackedPrimary.Id,
            Manga = trackedPrimary,
        };
        var pendingUnmatched = new MangaAlternativeTitle
        {
            Title = "Caller Pending Only",
            MangaId = trackedPrimary.Id,
            Manga = trackedPrimary,
        };
        trackedPrimary.OtherTitles.Add(pendingMatched);
        trackedPrimary.OtherTitles.Add(pendingUnmatched);
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Added, db.Entry(pendingMatched).State);
        Assert.Equal(EntityState.Added, db.Entry(pendingUnmatched).State);
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        DateTime committedMatchedCreatedAt;
        await using (ApplicationDbContext verify = await database.CreateContextAsync(ct))
        {
            List<MangaAlternativeTitle> storedTitles = await verify
                .MangaAlternativeTitles.AsNoTracking()
                .Where(t => t.MangaId == trackedPrimary.Id)
                .ToListAsync(ct);
            MangaAlternativeTitle storedMatched = Assert.Single(storedTitles, t =>
                t.Title == "Merged Manga"
            );
            committedMatchedCreatedAt = storedMatched.CreatedAt;
            Assert.DoesNotContain(storedTitles, t => t.Title == "Caller Pending Only");
        }

        MangaAlternativeTitle reconciled = trackedPrimary.OtherTitles.Single(t =>
            t.Title == "Merged Manga"
        );
        Assert.Same(pendingMatched, reconciled);
        Assert.Equal(EntityState.Unchanged, db.Entry(reconciled).State);
        Assert.Equal(trackedPrimary.Id, reconciled.MangaId);
        Assert.Equal(committedMatchedCreatedAt, reconciled.CreatedAt);
        Assert.Contains(pendingUnmatched, trackedPrimary.OtherTitles);
        Assert.Equal(EntityState.Added, db.Entry(pendingUnmatched).State);
        Assert.Equal(2, trackedPrimary.OtherTitles.Count);

        int saved = await db.SaveChangesAsync(ct);
        Assert.Equal(1, saved);
        await using (ApplicationDbContext verify = await database.CreateContextAsync(ct))
        {
            List<MangaAlternativeTitle> storedTitles = await verify
                .MangaAlternativeTitles.AsNoTracking()
                .Where(t => t.MangaId == trackedPrimary.Id)
                .ToListAsync(ct);
            Assert.Single(storedTitles, t => t.Title == "Merged Manga");
            Assert.Contains(storedTitles, t => t.Title == "Caller Pending Only");
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WithPendingPrimaryAndUntouchedPrimaryChapterEdits_PreservesThemAndCleansOnlyMovedChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Pending Primary Fields");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Chapter primaryChapter = CreateTestChapter(primaryManga, "primary1.cbz");
        primaryManga.Chapters.Add(primaryChapter);
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string primaryChapterPath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            primaryChapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(primaryChapterPath)!);
        await File.WriteAllTextAsync(primaryChapterPath, "primary content", ct);
        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        Chapter trackedPrimaryChapter = trackedPrimary.Chapters.Single();
        Chapter trackedMovedChapter = trackedMerged.Chapters.Single();
        trackedPrimary.PrimaryTitle = "Pending Primary Title";
        trackedPrimaryChapter.FileName = "pending-primary.cbz";
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedPrimary).State);
        Assert.Equal(EntityState.Modified, db.Entry(trackedPrimaryChapter).State);
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        Assert.Equal("Pending Primary Title", trackedPrimary.PrimaryTitle);
        Assert.Equal(EntityState.Modified, db.Entry(trackedPrimary).State);
        Assert.True(db.Entry(trackedPrimary).Property(m => m.PrimaryTitle).IsModified);
        Assert.False(db.Entry(trackedPrimary).Property(m => m.LibraryId).IsModified);
        Assert.False(db.Entry(trackedPrimary).Property(m => m.ModifiedAt).IsModified);

        Assert.Same(
            trackedPrimaryChapter,
            trackedPrimary.Chapters.Single(c => c.Id == primaryChapter.Id)
        );
        Assert.Equal("pending-primary.cbz", trackedPrimaryChapter.FileName);
        Assert.Equal(EntityState.Modified, db.Entry(trackedPrimaryChapter).State);
        Assert.True(db.Entry(trackedPrimaryChapter).Property(c => c.FileName).IsModified);
        Assert.False(db.Entry(trackedPrimaryChapter).Property(c => c.RelativePath).IsModified);
        Assert.False(db.Entry(trackedPrimaryChapter).Property(c => c.ModifiedAt).IsModified);

        Assert.Contains(trackedMovedChapter, trackedPrimary.Chapters);
        Assert.Equal(trackedPrimary.Id, trackedMovedChapter.MangaId);
        Assert.Equal(targetRelative, trackedMovedChapter.RelativePath);
        Assert.Equal(trackedPrimary, trackedMovedChapter.Manga);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedMovedChapter).State);
        Assert.False(db.Entry(trackedMovedChapter).Property(c => c.MangaId).IsModified);
        Assert.False(db.Entry(trackedMovedChapter).Property(c => c.RelativePath).IsModified);
        Assert.False(db.Entry(trackedMovedChapter).Property(c => c.ModifiedAt).IsModified);

        await using (ApplicationDbContext verify = await database.CreateContextAsync(ct))
        {
            Manga storedPrimary = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == primaryManga.Id, ct);
            Assert.Equal("Primary Manga", storedPrimary.PrimaryTitle);
            Chapter storedPrimaryChapter = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == primaryChapter.Id, ct);
            Assert.Equal("primary1.cbz", storedPrimaryChapter.FileName);
            Chapter storedMovedChapter = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(primaryManga.Id, storedMovedChapter.MangaId);
            Assert.Equal(targetRelative, storedMovedChapter.RelativePath);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_CrossLibrary_WithMultipleChapters_LoadsEachLibraryIndexOncePerOperation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateNamedLibrary("Merge Count Source");
        Library targetLibrary = CreateNamedLibrary("Merge Count Target");
        IndexLoadCountInterceptor interceptor = new();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);

        Manga primaryManga = CreateTestManga(targetLibrary, "Primary Manga");
        Manga mergedManga = CreateTestManga(sourceLibrary, "Merged Manga");
        Chapter[] chapters =
        [
            CreateTestChapter(mergedManga, "chapter1.cbz"),
            CreateTestChapter(mergedManga, "chapter2.cbz"),
            CreateTestChapter(mergedManga, "chapter3.cbz"),
        ];
        mergedManga.Chapters.AddRange(chapters);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.AddRange(primaryManga, mergedManga);
        await db.SaveChangesAsync(ct);

        // Leave a stray file in the source series directory so the post-move empty-directory
        // cleanup needs no fresh index load either: every counted load then comes from the two
        // preflight loads and nothing else. The target series directory is deliberately NOT
        // pre-created so the first chapter exercises the directory-creation settlement.
        string sourceSeriesDirectory = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath!,
            "Merged Manga"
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
            _mockMetadataHandling
                .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
                .Returns(
                    Task.FromResult(
                        new ExtractedMetadata("Merged Manga", $"Chapter {chapter.FileName}", "1")
                    )
                );
        }

        MangaMerger merger = new(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        // One full index load per library for the whole operation — the two preflight loads —
        // independent of the chapter count: the per-chapter directory-ensure, metadata and move
        // boundaries reuse the settled workspace snapshots instead of rebuilding either library
        // index per chapter. The pre-workspace code loaded both indexes once per boundary call
        // (2 + 1 + 3*3 = 12 here).
        Assert.Equal(2, interceptor.Count);

        // The merge itself completed: rows reparented, paths rewritten, files relocated.
        Assert.DoesNotContain(mergedManga.Id, db.MangaSeries.Select(m => m.Id));
        foreach (Chapter chapter in chapters)
        {
            Assert.Equal(primaryManga.Id, chapter.MangaId);
            Assert.Equal(Path.Combine("Primary Manga", chapter.FileName), chapter.RelativePath);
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

        Assert.False(
            LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath),
            "the source library gate must be released after the flow"
        );
        Assert.False(
            LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath),
            "the target library gate must be released after the flow"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_CrossLibrary_WithTwoSourceMangasInSameLibrary_LoadsLibraryIndexOncePerOperation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateNamedLibrary("Multi Source Library");
        Library targetLibrary = CreateNamedLibrary("Multi Target Library");
        IndexLoadCountInterceptor interceptor = new();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);

        Manga primaryManga = CreateTestManga(targetLibrary, "Primary Manga");
        Manga firstSource = CreateTestManga(sourceLibrary, "First Source");
        Manga secondSource = CreateTestManga(sourceLibrary, "Second Source");
        Chapter firstChapter = CreateTestChapter(firstSource, "chapter1.cbz");
        Chapter secondChapter = CreateTestChapter(secondSource, "chapter2.cbz");
        firstSource.Chapters.Add(firstChapter);
        secondSource.Chapters.Add(secondChapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.AddRange(primaryManga, firstSource, secondSource);
        await db.SaveChangesAsync(ct);

        (Manga Source, Chapter Chapter)[] sources =
        [
            (firstSource, firstChapter),
            (secondSource, secondChapter),
        ];
        var movedPaths = new List<(string SourcePath, string TargetPath)>();
        foreach ((Manga source, Chapter chapter) in sources)
        {
            // Leave a stray file in every source series directory so the post-move
            // empty-directory cleanup needs no fresh index load; every counted load then comes
            // from the planning preflight only.
            string sourceSeriesDirectory = Path.Combine(
                sourceLibrary.NotUpscaledLibraryPath!,
                source.PrimaryTitle!
            );
            Directory.CreateDirectory(sourceSeriesDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(sourceSeriesDirectory, "unrelated.txt"),
                "stray",
                ct
            );
            string sourcePath = Path.Combine(
                sourceLibrary.NotUpscaledLibraryPath!,
                chapter.RelativePath
            );
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            await File.WriteAllTextAsync(sourcePath, $"{chapter.FileName} content", ct);
            _mockMetadataHandling
                .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
                .Returns(
                    Task.FromResult(
                        new ExtractedMetadata(
                            source.PrimaryTitle!,
                            $"Chapter {chapter.FileName}",
                            "1"
                        )
                    )
                );
            string targetPath = Path.Combine(
                targetLibrary.NotUpscaledLibraryPath!,
                ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
            );
            movedPaths.Add((sourcePath, targetPath));
        }

        MangaMerger merger = new(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );
        var observedOperations =
            new List<(
                int MangaId,
                OriginalArchiveIndex SourceOriginals,
                OriginalArchiveIndex TargetOriginals,
                bool SourceStale,
                bool TargetStale
            )>();
        merger.OnOperationStarting = (mangaId, source, target) =>
            observedOperations.Add((mangaId, source, target, source.IsStale, target.IsStale));

        await merger.MergeAsync(primaryManga, [firstSource, secondSource], ct);

        // The source library index is loaded once during planning and shared by both source
        // mangas, but each merge operation must receive its own clone: the first operation's
        // boundary invalidates the instances it was handed, so a shared instance would reach the
        // second operation already stale. The second operation's source slot then settles
        // fail-closed and reloads one fresh index through its workspace loader (2 planning loads
        // + 1 reload), while both operations' own snapshots must still be distinct and current
        // when their file work starts.
        Assert.Equal(2, observedOperations.Count);
        Assert.Equal(2, observedOperations.Select(o => o.MangaId).Distinct().Count());
        Assert.Equal(2, observedOperations.Select(o => o.SourceOriginals).Distinct().Count());
        Assert.Equal(2, observedOperations.Select(o => o.TargetOriginals).Distinct().Count());
        Assert.All(observedOperations, o => Assert.False(o.SourceStale));
        Assert.All(observedOperations, o => Assert.False(o.TargetStale));
        Assert.Equal(3, interceptor.Count);
        Assert.DoesNotContain(firstSource.Id, db.MangaSeries.Select(m => m.Id));
        Assert.DoesNotContain(secondSource.Id, db.MangaSeries.Select(m => m.Id));
        foreach ((Manga _, Chapter chapter) in sources)
        {
            Assert.Equal(primaryManga.Id, chapter.MangaId);
            Assert.Equal(Path.Combine("Primary Manga", chapter.FileName), chapter.RelativePath);
        }

        foreach ((string sourcePath, string targetPath) in movedPaths)
        {
            Assert.False(File.Exists(sourcePath), $"expected '{sourcePath}' to be moved away");
            Assert.True(File.Exists(targetPath), $"expected '{targetPath}' to exist");
        }

        Assert.False(
            LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath),
            "the source library gate must be released after the flow"
        );
        Assert.False(
            LibraryArchiveMutationGate.IsTracked(targetLibrary.NotUpscaledLibraryPath),
            "the target library gate must be released after the flow"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_SameLibrary_WithMultipleChapters_LoadsLibraryIndexOncePerOperation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Merge Count Same");
        IndexLoadCountInterceptor interceptor = new();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);

        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter[] chapters =
        [
            CreateTestChapter(mergedManga, "chapter1.cbz"),
            CreateTestChapter(mergedManga, "chapter2.cbz"),
            CreateTestChapter(mergedManga, "chapter3.cbz"),
        ];
        mergedManga.Chapters.AddRange(chapters);
        db.Libraries.Add(library);
        db.MangaSeries.AddRange(primaryManga, mergedManga);
        await db.SaveChangesAsync(ct);

        // Leave a stray file in the source series directory so the post-move empty-directory
        // cleanup needs no fresh index load; the target series directory is deliberately not
        // pre-created so the first chapter exercises the directory-creation settlement of both
        // the same-library source slot and the shared target slot.
        string sourceSeriesDirectory = Path.Combine(
            library.NotUpscaledLibraryPath!,
            "Merged Manga"
        );
        Directory.CreateDirectory(sourceSeriesDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(sourceSeriesDirectory, "unrelated.txt"),
            "stray",
            ct
        );
        foreach (Chapter chapter in chapters)
        {
            string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            await File.WriteAllTextAsync(sourcePath, $"{chapter.FileName} content", ct);
            _mockMetadataHandling
                .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
                .Returns(
                    Task.FromResult(
                        new ExtractedMetadata("Merged Manga", $"Chapter {chapter.FileName}", "1")
                    )
                );
        }

        MangaMerger merger = new(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        // A same-library merge loads the library index exactly once for the whole operation: the
        // single preflight load. Both workspace slots are seeded from it (the source side from
        // the union of the pre-transaction entries) and settled per chapter instead of reloading.
        Assert.Equal(1, interceptor.Count);

        Assert.DoesNotContain(mergedManga.Id, db.MangaSeries.Select(m => m.Id));
        foreach (Chapter chapter in chapters)
        {
            Assert.Equal(primaryManga.Id, chapter.MangaId);
            Assert.Equal(Path.Combine("Primary Manga", chapter.FileName), chapter.RelativePath);
            Assert.True(
                File.Exists(Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath)),
                $"expected {chapter.FileName} at the target path"
            );
            Assert.False(
                File.Exists(
                    Path.Combine(library.NotUpscaledLibraryPath!, "Merged Manga", chapter.FileName)
                ),
                $"expected {chapter.FileName} to be gone from the source path"
            );
        }

        Assert.False(
            LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath),
            "the library gate must be released after the flow"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_CrossLibrary_WithUpscaledChapters_LoadsEachLibraryIndexOncePerOperation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateNamedLibrary("Upscaled Count Source");
        Library targetLibrary = CreateNamedLibrary("Upscaled Count Target");
        IndexLoadCountInterceptor interceptor = new();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);

        Manga primaryManga = CreateTestManga(targetLibrary, "Primary Manga");
        Manga mergedManga = CreateTestManga(sourceLibrary, "Merged Manga");
        Chapter[] chapters =
        [
            CreateTestChapter(mergedManga, "chapter1.cbz", isUpscaled: true),
            CreateTestChapter(mergedManga, "chapter2.cbz", isUpscaled: true),
            CreateTestChapter(mergedManga, "chapter3.cbz", isUpscaled: true),
        ];
        mergedManga.Chapters.AddRange(chapters);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.AddRange(primaryManga, mergedManga);
        await db.SaveChangesAsync(ct);

        // Stray files under both source series directories keep the post-move empty-directory
        // cleanup from acquiring a session (which would load a fresh index) and ensure no source
        // directory is left empty to sweep.
        foreach (
            string root in new[]
            {
                sourceLibrary.NotUpscaledLibraryPath!,
                sourceLibrary.UpscaledLibraryPath!,
            }
        )
        {
            string seriesDirectory = Path.Combine(root, "Merged Manga");
            Directory.CreateDirectory(seriesDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(seriesDirectory, "unrelated.txt"),
                "stray",
                ct
            );
        }

        foreach (Chapter chapter in chapters)
        {
            string sourceOriginal = Path.Combine(
                sourceLibrary.NotUpscaledLibraryPath!,
                chapter.RelativePath
            );
            CreateCbz(
                sourceOriginal,
                ["001.png"],
                ComicInfoXml("Merged Manga", $"Chapter {chapter.FileName}", "1")
            );
            string sourceUpscaled = Path.Combine(
                sourceLibrary.UpscaledLibraryPath!,
                chapter.RelativePath
            );
            CreateCbz(
                sourceUpscaled,
                ["001.png"],
                ComicInfoXml("Merged Manga", $"Chapter {chapter.FileName}", "2")
            );
        }

        var metadataHandling = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        var metadataChanger = new MangaMetadataChanger(
            metadataHandling,
            db,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
        var merger = new MangaMerger(
            db,
            metadataHandling,
            metadataChanger,
            _mockLogger,
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        // One full index load per library for the whole operation — the two preflight loads. The
        // upscaled title applications reuse the settled workspace snapshots (a composite of both
        // libraries' slots covering the cross-library source roots) under one held batch per
        // chapter and settle its publication back into both slots.
        Assert.Equal(2, interceptor.Count);

        Assert.DoesNotContain(mergedManga.Id, db.MangaSeries.Select(m => m.Id));
        foreach (Chapter chapter in chapters)
        {
            Assert.Equal(primaryManga.Id, chapter.MangaId);
            string expectedOriginal = Path.Combine(
                targetLibrary.NotUpscaledLibraryPath!,
                chapter.RelativePath
            );
            string expectedUpscaled = Path.Combine(
                targetLibrary.UpscaledLibraryPath!,
                chapter.RelativePath
            );
            Assert.True(File.Exists(expectedOriginal), $"expected {chapter.FileName} at target");
            Assert.False(
                File.Exists(
                    Path.Combine(
                        sourceLibrary.NotUpscaledLibraryPath!,
                        "Merged Manga",
                        chapter.FileName
                    )
                )
            );
            Assert.True(
                File.Exists(expectedUpscaled),
                $"expected upscaled {chapter.FileName} at target"
            );
            Assert.False(
                File.Exists(
                    Path.Combine(
                        sourceLibrary.UpscaledLibraryPath!,
                        "Merged Manga",
                        chapter.FileName
                    )
                )
            );
            ComicInfoReadResult upscaledMetadata = await metadataHandling.ReadComicInfoAsync(
                expectedUpscaled
            );
            Assert.True(upscaledMetadata.HasComicInfo);
            Assert.Equal("Primary Manga", upscaledMetadata.Metadata.Series);
        }

        Assert.False(
            LibraryArchiveMutationGate.IsTracked(sourceLibrary.NotUpscaledLibraryPath),
            "the source library gate must be released after the flow"
        );
        Assert.False(
            LibraryArchiveMutationGate.IsTracked(targetLibrary.UpscaledLibraryPath),
            "the target library gate must be released after the flow"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_SameLibrary_WithUpscaledChapters_LoadsLibraryIndexOncePerOperation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Upscaled Count Same");
        IndexLoadCountInterceptor interceptor = new();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);

        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter[] chapters =
        [
            CreateTestChapter(mergedManga, "chapter1.cbz", isUpscaled: true),
            CreateTestChapter(mergedManga, "chapter2.cbz", isUpscaled: true),
            CreateTestChapter(mergedManga, "chapter3.cbz", isUpscaled: true),
        ];
        mergedManga.Chapters.AddRange(chapters);
        db.Libraries.Add(library);
        db.MangaSeries.AddRange(primaryManga, mergedManga);
        await db.SaveChangesAsync(ct);

        foreach (
            string root in new[] { library.NotUpscaledLibraryPath!, library.UpscaledLibraryPath! }
        )
        {
            string seriesDirectory = Path.Combine(root, "Merged Manga");
            Directory.CreateDirectory(seriesDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(seriesDirectory, "unrelated.txt"),
                "stray",
                ct
            );
        }

        foreach (Chapter chapter in chapters)
        {
            string sourceOriginal = Path.Combine(
                library.NotUpscaledLibraryPath!,
                chapter.RelativePath
            );
            CreateCbz(
                sourceOriginal,
                ["001.png"],
                ComicInfoXml("Merged Manga", $"Chapter {chapter.FileName}", "1")
            );
            string sourceUpscaled = Path.Combine(
                library.UpscaledLibraryPath!,
                chapter.RelativePath
            );
            CreateCbz(
                sourceUpscaled,
                ["001.png"],
                ComicInfoXml("Merged Manga", $"Chapter {chapter.FileName}", "2")
            );
        }

        var metadataHandling = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        var metadataChanger = new MangaMetadataChanger(
            metadataHandling,
            db,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
        var merger = new MangaMerger(
            db,
            metadataHandling,
            metadataChanger,
            _mockLogger,
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        // A same-library merge loads the library index exactly once for the whole operation; the
        // upscaled title applications reuse the settled workspace slots under the held batch and
        // settle each publication, so no chapter triggers a fresh load.
        Assert.Equal(1, interceptor.Count);

        Assert.DoesNotContain(mergedManga.Id, db.MangaSeries.Select(m => m.Id));
        foreach (Chapter chapter in chapters)
        {
            Assert.Equal(primaryManga.Id, chapter.MangaId);
            string expectedOriginal = Path.Combine(
                library.NotUpscaledLibraryPath!,
                chapter.RelativePath
            );
            string expectedUpscaled = Path.Combine(
                library.UpscaledLibraryPath!,
                chapter.RelativePath
            );
            Assert.True(File.Exists(expectedOriginal), $"expected {chapter.FileName} at target");
            Assert.True(
                File.Exists(expectedUpscaled),
                $"expected upscaled {chapter.FileName} at target"
            );
            Assert.False(
                File.Exists(
                    Path.Combine(library.NotUpscaledLibraryPath!, "Merged Manga", chapter.FileName)
                )
            );
            Assert.False(
                File.Exists(
                    Path.Combine(library.UpscaledLibraryPath!, "Merged Manga", chapter.FileName)
                )
            );
            ComicInfoReadResult upscaledMetadata = await metadataHandling.ReadComicInfoAsync(
                expectedUpscaled
            );
            Assert.True(upscaledMetadata.HasComicInfo);
            Assert.Equal("Primary Manga", upscaledMetadata.Metadata.Series);
        }

        Assert.False(
            LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath),
            "the library gate must be released after the flow"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_CrossLibrary_EmptySourceDirectoryCleanupReusesWorkspaceSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library sourceLibrary = CreateNamedLibrary("Cleanup Count Source");
        Library targetLibrary = CreateNamedLibrary("Cleanup Count Target");
        IndexLoadCountInterceptor interceptor = new();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);

        Manga primaryManga = CreateTestManga(targetLibrary, "Primary Manga");
        Manga mergedManga = CreateTestManga(sourceLibrary, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        db.Libraries.AddRange(sourceLibrary, targetLibrary);
        db.MangaSeries.AddRange(primaryManga, mergedManga);
        await db.SaveChangesAsync(ct);

        string sourceSeriesDirectory = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath!,
            "Merged Manga"
        );
        string sourcePath = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath!,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(
                Task.FromResult(
                    new ExtractedMetadata("Merged Manga", $"Chapter {chapter.FileName}", "1")
                )
            );

        MangaMerger merger = new(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        Assert.True(
            File.Exists(
                Path.Combine(targetLibrary.NotUpscaledLibraryPath!, "Primary Manga", "chapter1.cbz")
            )
        );
        Assert.False(Directory.Exists(sourceSeriesDirectory));
        Assert.Equal(2, interceptor.Count);
    }

    /// <summary>
    ///     Counts the SELECT queries that rebuild a full library original-archive index: the
    ///     index loader is the only query that selects the chapter projection by joining
    ///     <c>Chapters</c> against <c>MangaSeries</c> filtered on the library, while the
    ///     merger's own per-manga collection loads filter <c>Chapters</c> by <c>MangaId</c>
    ///     alone and never join. Requiring a SELECT statement matters per provider:
    ///     PostgreSQL composes several INSERT/UPDATE/DELETE statements into one CommandText
    ///     (e.g. the chapter reparent batch together with the series delete, or the seeding
    ///     inserts across tables) and those write commands still pass through reader
    ///     interception, so their text can mention both tables without being an index load.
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

    private sealed class ThrowingWriteCommandInterceptor : DbCommandInterceptor
    {
        private int _writeAttempts;

        public int WriteAttempts => Volatile.Read(ref _writeAttempts);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            ThrowIfWrite(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            ThrowIfWrite(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            ThrowIfWrite(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            ThrowIfWrite(command);
            return result;
        }

        private void ThrowIfWrite(DbCommand command)
        {
            string text = command.CommandText;
            if (
                text.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                || text.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                || text.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref _writeAttempts);
                throw new InvalidOperationException("injected merge database failure");
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WithPendingAddedPrimaryChapter_PreservesItInCallerGraph()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Pending Added Chapter");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath!, targetRelative);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        var pendingAdded = new Chapter
        {
            FileName = "pending.cbz",
            RelativePath = Path.Combine("Primary Manga", "pending.cbz"),
            Manga = trackedPrimary,
            MangaId = trackedPrimary.Id,
        };
        trackedPrimary.Chapters.Add(pendingAdded);
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Added, db.Entry(pendingAdded).State);
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        Assert.Contains(pendingAdded, trackedPrimary.Chapters);
        Assert.Equal(EntityState.Added, db.Entry(pendingAdded).State);
        Chapter committedChapter = trackedPrimary.Chapters.Single(c => c.Id == chapter.Id);
        Assert.Equal(targetRelative, committedChapter.RelativePath);
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenPostCommitReadBackFails_PreservesPendingAddedTitleCreatedAt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Readback CreatedAt");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        DateTime pendingCreatedAt = new(2022, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var pendingAdded = new MangaAlternativeTitle
        {
            Title = "Merged Manga",
            MangaId = trackedPrimary.Id,
            Manga = trackedPrimary,
            CreatedAt = pendingCreatedAt,
        };
        trackedPrimary.OtherTitles.Add(pendingAdded);
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Added, db.Entry(pendingAdded).State);
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );
        merger.AfterDatabaseCommitForTests = _ =>
            Task.FromException(new InvalidOperationException("injected read-back failure"));

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        MangaAlternativeTitle reconciled = trackedPrimary.OtherTitles.Single(t =>
            t.Title == "Merged Manga"
        );
        Assert.Same(pendingAdded, reconciled);
        Assert.Equal(pendingCreatedAt, reconciled.CreatedAt);
        Assert.Equal(EntityState.Unchanged, db.Entry(reconciled).State);
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.True(
            await verify.MangaAlternativeTitles.AnyAsync(
                t => t.MangaId == primaryManga.Id && t.Title == "Merged Manga",
                ct
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WithStaleCallerLibraryRoots_AppliesUpscaledTitleUsingFreshLibraryRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Stale Caller Roots");
        string freshNotUpscaled = Path.Combine(
            _tempDir,
            $"stale-caller-fresh-not-{Guid.NewGuid():N}"
        );
        string freshUpscaled = Path.Combine(_tempDir, $"stale-caller-fresh-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(freshNotUpscaled);
        Directory.CreateDirectory(freshUpscaled);
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz", isUpscaled: true);
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        Library staleCallerLibrary = trackedPrimary.Library!;
        Assert.Equal(library.UpscaledLibraryPath, staleCallerLibrary.UpscaledLibraryPath);

        await using (
            ApplicationDbContext external = new ApplicationDbContext(database.CreateOptions())
        )
        {
            Library storedLibrary = await external.Libraries.SingleAsync(
                l => l.Id == library.Id,
                ct
            );
            storedLibrary.NotUpscaledLibraryPath = freshNotUpscaled;
            storedLibrary.UpscaledLibraryPath = freshUpscaled;
            await external.SaveChangesAsync(ct);
        }

        string sourceOriginal = Path.Combine(freshNotUpscaled, chapter.RelativePath);
        CreateCbz(sourceOriginal, ["001.png"], ComicInfoXml("Merged Manga", "Chapter 1", "1"));
        string sourceUpscaled = Path.Combine(freshUpscaled, chapter.RelativePath);
        CreateCbz(sourceUpscaled, ["001.png"], ComicInfoXml("Merged Manga", "Chapter 1", "2"));
        string expectedOriginal = Path.Combine(
            freshNotUpscaled,
            ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
        );
        string expectedUpscaled = Path.Combine(
            freshUpscaled,
            ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
        );

        var metadataHandling = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        var metadataChanger = new MangaMetadataChanger(
            metadataHandling,
            db,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
        var merger = new MangaMerger(
            db,
            metadataHandling,
            metadataChanger,
            _mockLogger,
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        Assert.True(File.Exists(expectedOriginal), "expected original at the fresh library root");
        Assert.True(File.Exists(expectedUpscaled), "expected upscaled at the fresh library root");
        Assert.False(File.Exists(sourceUpscaled));
        Assert.False(
            File.Exists(
                Path.Combine(
                    library.UpscaledLibraryPath!,
                    ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
                )
            )
        );
        Assert.Equal(freshUpscaled, staleCallerLibrary.UpscaledLibraryPath);
        Assert.Equal(freshNotUpscaled, staleCallerLibrary.NotUpscaledLibraryPath);
        Assert.Equal(EntityState.Unchanged, db.Entry(staleCallerLibrary).State);
        ComicInfoReadResult upscaledMetadata = await metadataHandling.ReadComicInfoAsync(
            expectedUpscaled
        );
        Assert.True(upscaledMetadata.HasComicInfo);
        Assert.Equal("Primary Manga", upscaledMetadata.Metadata.Series);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenReadBackSucceedsWithDefaultCreatedAt_MapsDefaultCreatedAtOntoDetachedPrimaryTitle()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Readback Default CreatedAt");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.SkipTimestampUpdates = true;
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            seed.MangaAlternativeTitles.Add(
                new MangaAlternativeTitle
                {
                    Title = "Default Created At Title",
                    Manga = primaryManga,
                    CreatedAt = default,
                }
            );
            await seed.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        MangaAlternativeTitle detachedTitle = trackedPrimary.OtherTitles.Single(t =>
            t.Title == "Default Created At Title"
        );
        Assert.Equal(default, detachedTitle.CreatedAt);
        DateTime pendingCreatedAt = new(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        detachedTitle.CreatedAt = pendingCreatedAt;
        db.Entry(detachedTitle).State = EntityState.Detached;
        Assert.Equal(EntityState.Detached, db.Entry(detachedTitle).State);
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

        MangaAlternativeTitle reconciled = trackedPrimary.OtherTitles.Single(t =>
            t.Title == "Default Created At Title"
        );
        Assert.Same(detachedTitle, reconciled);
        Assert.Equal(default, reconciled.CreatedAt);
        Assert.Equal(EntityState.Unchanged, db.Entry(reconciled).State);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_WhenCommittedGraphMappingFails_CrossLibraryUpscaledTitleUsesPrimaryLibraryContextAndSchedulesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library primaryLibrary = CreateNamedLibrary("mapping_failure_primary");
        Library sourceLibrary = CreateNamedLibrary("mapping_failure_source");
        Manga primaryManga = CreateTestManga(primaryLibrary, "Primary Manga");
        Manga mergedManga = CreateTestManga(sourceLibrary, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz", isUpscaled: true);
        mergedManga.Chapters.Add(chapter);

        await _dbContext.Libraries.AddRangeAsync([primaryLibrary, sourceLibrary], ct);
        await _dbContext.MangaSeries.AddRangeAsync([primaryManga, mergedManga], ct);
        await _dbContext.SaveChangesAsync(ct);

        string sourceOriginal = Path.Combine(
            sourceLibrary.NotUpscaledLibraryPath!,
            chapter.RelativePath
        );
        CreateCbz(sourceOriginal, ["001.png"], ComicInfoXml("Merged Manga", "Chapter 1", "1"));
        string sourceUpscaled = Path.Combine(
            sourceLibrary.UpscaledLibraryPath!,
            chapter.RelativePath
        );
        CreateCbz(sourceUpscaled, ["001.png"], ComicInfoXml("Merged Manga", "Chapter 1", "2"));
        string expectedOriginal = Path.Combine(
            primaryLibrary.NotUpscaledLibraryPath!,
            ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
        );
        string expectedUpscaled = Path.Combine(
            primaryLibrary.UpscaledLibraryPath!,
            ChapterArchivePath.Relative("Primary Manga", chapter.FileName)
        );

        var realMetadataHandling = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        var realMetadataChanger = new MangaMetadataChanger(
            realMetadataHandling,
            _dbContext,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            taskQueue,
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
        var schedulerServices = new ServiceCollection();
        schedulerServices.AddSingleton(_dbContext);
        schedulerServices.AddTestUnifiedTaskScheduler();
        using ServiceProvider schedulerProvider = schedulerServices.BuildServiceProvider();
        UnifiedTaskScheduler mergerScheduler = TestSchedulerFactory.Create(schedulerProvider);
        var merger = new MangaMerger(
            _dbContext,
            realMetadataHandling,
            realMetadataChanger,
            _mockLogger,
            new GenericFileSystem(),
            _mockChapterChangedNotifier,
            mergerScheduler
        );
        merger.BeforeMapCommittedMergeToCallerGraphForTests = () =>
            throw new InvalidOperationException("injected committed graph mapping failure");

        await merger.MergeAsync(primaryManga, [mergedManga], ct);

        Assert.False(File.Exists(sourceOriginal));
        Assert.True(File.Exists(expectedOriginal));
        Assert.False(File.Exists(sourceUpscaled));
        Assert.True(File.Exists(expectedUpscaled));
        ComicInfoReadResult movedMetadata = await realMetadataHandling.ReadComicInfoAsync(
            expectedUpscaled
        );
        Assert.True(movedMetadata.HasComicInfo);
        Assert.Equal("Primary Manga", movedMetadata.Metadata.Series);
        Assert.True(
            await _dbContext
                .PersistedTasks.AsNoTracking()
                .AnyAsync(
                    t =>
                        t.TaskType == nameof(LibraryIntegrityCheckTask)
                        && t.Status == PersistedTaskStatus.Pending,
                    ct
                )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAsync_PlanningAndIndexLoadsUseFreshContextsNotSharedCircuitContext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library = CreateNamedLibrary("Fresh Context Merge");
        Manga primaryManga = CreateTestManga(library, "Primary Manga");
        Manga mergedManga = CreateTestManga(library, "Merged Manga");
        Chapter chapter = CreateTestChapter(mergedManga, "chapter1.cbz");
        mergedManga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.AddRange(primaryManga, mergedManga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter content", ct);
        string targetRelative = ChapterArchivePath.Relative("Primary Manga", chapter.FileName);
        string targetPath = Path.Combine(library.NotUpscaledLibraryPath!, targetRelative);
        _mockMetadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Merged Manga", "Chapter 1", "1")));

        var interceptor = new RejectSharedContextIndexLoadInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        interceptor.SharedContext = db;
        Manga trackedPrimary = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == primaryManga.Id, ct);
        Manga trackedMerged = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == mergedManga.Id, ct);
        var merger = new MangaMerger(
            db,
            _mockMetadataHandling,
            _mockMetadataChanger,
            _mockLogger,
            _mockFileSystem,
            _mockChapterChangedNotifier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await merger.MergeAsync(trackedPrimary, [trackedMerged], ct);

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

    private static string NormalizeMetadataPath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return path;
        }
    }

    private Library CreateNamedLibrary(string name)
    {
        string notUpscaledPath = Path.Combine(_tempDir, $"{name}_not_upscaled");
        string upscaledPath = Path.Combine(_tempDir, $"{name}_upscaled");
        Directory.CreateDirectory(notUpscaledPath);
        Directory.CreateDirectory(upscaledPath);
        return new Library
        {
            Id = TestIds.Next(),
            Name = name,
            NotUpscaledLibraryPath = notUpscaledPath,
            UpscaledLibraryPath = upscaledPath,
        };
    }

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

    private static void CreateCbz(string path, IReadOnlyList<string> pages, string? comicInfoXml)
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
}
