using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

public class UpscaledChapterFileHelperTests : IDisposable
{
    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly IMetadataHandlingService _metadataHandling =
        Substitute.For<IMetadataHandlingService>();
    private readonly string _tempDir;

    public UpscaledChapterFileHelperTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("upscaled-helper-test-").FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_CorrectsSeriesAndChapterNumber_PreservingTitle()
    {
        string path = Path.Combine(_tempDir, "chapter.cbz");
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 5", "1")));

        bool changed = await UpscaledChapterFileHelper.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.True(changed);
        await _metadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                path,
                Arg.Is<ExtractedMetadata>(m =>
                    m.Series == "New Series" && m.ChapterTitle == "Chapter 5" && m.Number == "5"
                )
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenAlreadyCorrect_DoesNotWrite()
    {
        string path = Path.Combine(_tempDir, "chapter.cbz");
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Current Series", "Chapter 5", "5")));

        bool changed = await UpscaledChapterFileHelper.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "Current Series",
            TestContext.Current.CancellationToken
        );

        Assert.False(changed);
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndTargetExists_ReconcilesTarget()
    {
        var fileSystem = Substitute.For<IFileSystem>();
        string sourcePath = Path.Combine(_tempDir, "old_title", "chapter.cbz");
        string targetPath = Path.Combine(_tempDir, "new_title", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(targetPath, "adopted", TestContext.Current.CancellationToken);

        fileSystem.FileExists(sourcePath).Returns(false);
        fileSystem.FileExists(targetPath).Returns(true);
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));

        var chapter = new Chapter
        {
            FileName = "chapter.cbz",
            RelativePath = Path.Combine("New Series", "chapter.cbz"),
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = Path.Combine(_tempDir, "upscaled"),
                },
            },
        };

        bool handled = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
            fileSystem,
            _metadataHandling,
            _logger,
            chapter,
            sourcePath,
            targetPath,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.True(handled);
        Assert.Equal(
            "adopted",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        fileSystem.DidNotReceive().Move(Arg.Any<string>(), Arg.Any<string>());
        await _metadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                targetPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Series")
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenTargetValidAndSourceInvalid_PreservesBoth()
    {
        (Chapter chapter, string originalPath, string sourcePath, string targetPath) =
            SetupConflict();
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
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        _metadataHandling.PagesEqualAsync(originalPath, targetPath).Returns(Task.FromResult(true));
        _metadataHandling.PagesEqualAsync(originalPath, sourcePath).Returns(Task.FromResult(false));

        bool handled = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
            new GenericFileSystem(),
            _metadataHandling,
            _logger,
            chapter,
            sourcePath,
            targetPath,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.False(handled);
        Assert.Equal(
            "stale-source-bytes",
            await File.ReadAllTextAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "adopted-target-bytes",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                targetPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Series")
            );
        AssertWarningLogged("does not match the original archive");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenNeitherTargetNorSourceValid_PreservesBoth()
    {
        (Chapter chapter, string originalPath, string sourcePath, string targetPath) =
            SetupConflict();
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
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        _metadataHandling.PagesEqualAsync(originalPath, targetPath).Returns(Task.FromResult(false));
        _metadataHandling.PagesEqualAsync(originalPath, sourcePath).Returns(Task.FromResult(false));

        bool handled = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
            new GenericFileSystem(),
            _metadataHandling,
            _logger,
            chapter,
            sourcePath,
            targetPath,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.False(handled);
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
        AssertWarningLogged("Neither the existing upscaled chapter");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenOriginalMissing_PreservesBoth()
    {
        (Chapter chapter, string originalPath, string sourcePath, string targetPath) =
            SetupConflict();
        // Deliberately do not create the original archive: page identity cannot be verified.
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
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));

        bool handled = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
            new GenericFileSystem(),
            _metadataHandling,
            _logger,
            chapter,
            sourcePath,
            targetPath,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.False(handled);
        Assert.False(File.Exists(originalPath));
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
        await _metadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                targetPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Series")
            );
        AssertWarningLogged("Leaving both files untouched");
        await _metadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenTargetMetadataUnreadable_ContinuesAndReplacesInvalidTarget()
    {
        (Chapter chapter, string originalPath, string sourcePath, string targetPath) =
            SetupConflict();
        await File.WriteAllTextAsync(
            originalPath,
            "original",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            sourcePath,
            "valid-source-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            targetPath,
            "invalid-target-bytes",
            TestContext.Current.CancellationToken
        );
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(
                Task.FromException<ExtractedMetadata>(
                    new InvalidDataException("corrupt target metadata")
                )
            );
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        _metadataHandling.PagesEqualAsync(originalPath, targetPath).Returns(Task.FromResult(false));
        _metadataHandling.PagesEqualAsync(originalPath, sourcePath).Returns(Task.FromResult(true));

        bool handled = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
            new GenericFileSystem(),
            _metadataHandling,
            _logger,
            chapter,
            sourcePath,
            targetPath,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.True(handled);
        Assert.False(File.Exists(sourcePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(sourcePath)!));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "valid-source-bytes",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                sourcePath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Series")
            );
        _logger
            .Received(1)
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("Could not update metadata on existing upscaled chapter")
                ),
                Arg.Is<Exception>(e => e is InvalidDataException),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMetadataUnreadable_StillMovesArchive()
    {
        (Chapter chapter, string originalPath, string sourcePath, string targetPath) =
            SetupConflict();
        await File.WriteAllTextAsync(
            originalPath,
            "original",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            sourcePath,
            "valid-source-bytes",
            TestContext.Current.CancellationToken
        );
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(
                Task.FromException<ExtractedMetadata>(
                    new InvalidDataException("corrupt source metadata")
                )
            );

        bool handled = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
            new GenericFileSystem(),
            _metadataHandling,
            _logger,
            chapter,
            sourcePath,
            targetPath,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.True(handled);
        Assert.False(File.Exists(sourcePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(sourcePath)!));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "valid-source-bytes",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        _logger
            .Received(1)
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("Could not update metadata on upscaled chapter")
                ),
                Arg.Is<Exception>(e => e is InvalidDataException),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private (
        Chapter Chapter,
        string OriginalPath,
        string SourcePath,
        string TargetPath
    ) SetupConflict()
    {
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        var chapter = new Chapter
        {
            FileName = "chapter.cbz",
            RelativePath = Path.Combine("New Series", "chapter.cbz"),
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notUpscaledRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(chapter.NotUpscaledFullPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        return (chapter, chapter.NotUpscaledFullPath, sourcePath, targetPath);
    }

    private void AssertWarningLogged(string fragment)
    {
        _logger
            .Received(1)
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains(fragment)),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }
}
