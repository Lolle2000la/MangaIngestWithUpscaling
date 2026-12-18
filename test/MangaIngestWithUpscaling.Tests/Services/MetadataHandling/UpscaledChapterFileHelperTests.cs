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
    public async Task EnsureSeriesMetadataAsync_WhenMetadataReadTaskIsNull_ReturnsFalseWithoutThrowing()
    {
        string path = Path.Combine(_tempDir, "chapter.cbz");
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns((Task<ExtractedMetadata>?)null);

        bool changed = await UpscaledChapterFileHelper.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.False(changed);
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenMetadataResultIsNull_ReturnsFalseWithoutThrowing()
    {
        string path = Path.Combine(_tempDir, "chapter.cbz");
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult<ExtractedMetadata>(null!));

        bool changed = await UpscaledChapterFileHelper.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.False(changed);
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenMetadataReadThrows_LogsAndLeavesFileUntouched()
    {
        string path = Path.Combine(_tempDir, "chapter.cbz");
        byte[] originalBytes = "untouched-content"u8.ToArray();
        await File.WriteAllBytesAsync(path, originalBytes, TestContext.Current.CancellationToken);
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromException<ExtractedMetadata>(new InvalidDataException("locked")));

        bool changed = await UpscaledChapterFileHelper.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.False(changed);
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLoggedWithException<InvalidDataException>(
            "Could not update metadata for upscaled chapter"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithRealCorruptCbz_DoesNotThrowOrModifyBytes()
    {
        string path = Path.Combine(_tempDir, "corrupt.cbz");
        byte[] corruptBytes = "not-a-zip-archive"u8.ToArray();
        await File.WriteAllBytesAsync(path, corruptBytes, TestContext.Current.CancellationToken);
        var realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );

        bool changed = await UpscaledChapterFileHelper.EnsureSeriesMetadataAsync(
            realMetadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.False(changed);
        Assert.Equal(
            corruptBytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedWithException<InvalidDataException>(
            "Could not update metadata for upscaled chapter"
        );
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
    public async Task MoveUpscaledFileWithReconciliation_WhenBothExistWithDifferentBytes_PreservesBoth()
    {
        (Chapter chapter, string _, string sourcePath, string targetPath) = SetupConflict();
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
        _metadataHandling
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult(true));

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
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _metadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        AssertWarningLogged("not byte-identical");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenPageNamesEqualButBytesDiffer_PreservesBoth()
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
            "same-length-aaaa",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            targetPath,
            "same-length-bbbb",
            TestContext.Current.CancellationToken
        );
        // Page-name equality is true for both archives (old logic would delete source/overwrite
        // target), but the bytes differ. The helper must never consult page equality for this.
        _metadataHandling
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult(true));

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
            "same-length-aaaa",
            await File.ReadAllTextAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "same-length-bbbb",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("not byte-identical");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenTargetUnreadableOrPageCheckThrows_PreservesBoth()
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
                    new InvalidDataException("corrupt/locked target metadata")
                )
            );
        _metadataHandling
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns<Task<bool>>(_ => throw new InvalidOperationException("page check failed"));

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
            "valid-source-bytes",
            await File.ReadAllTextAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "invalid-target-bytes",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("not byte-identical");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenByteComparisonReadThrows_PreservesBothUnchanged()
    {
        // Regression guard: an unreadable archive makes File.OpenRead throw inside
        // FilesAreByteIdentical; the read-error path must return false (never throw, never treat
        // the files as identical) so neither archive is overwritten or deleted. The two files
        // hold identical bytes, so only the read failure can stop the merge path.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        (Chapter chapter, string originalPath, string sourcePath, string targetPath) =
            SetupConflict();
        byte[] archiveBytes = "identical-archive-bytes"u8.ToArray();
        await File.WriteAllTextAsync(
            originalPath,
            "original",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            sourcePath,
            archiveBytes,
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            targetPath,
            archiveBytes,
            TestContext.Current.CancellationToken
        );
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));

        UnixFileMode originalTargetMode = File.GetUnixFileMode(targetPath);
        bool handled;
        try
        {
            File.SetUnixFileMode(targetPath, UnixFileMode.None);
            Assert.True(File.Exists(targetPath));
            var unreadableTarget = new FileInfo(targetPath);
            Assert.True(unreadableTarget.Exists);
            Assert.Equal(archiveBytes.Length, unreadableTarget.Length);

            bool readBlocked = false;
            try
            {
                using FileStream probe = File.OpenRead(targetPath);
            }
            catch (UnauthorizedAccessException)
            {
                readBlocked = true;
            }

            Assert.SkipWhen(!readBlocked, "This user can still read a chmod 000 file.");

            handled = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken
            );
        }
        finally
        {
            File.SetUnixFileMode(targetPath, originalTargetMode);
        }

        Assert.False(handled);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            archiveBytes,
            await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            archiveBytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _metadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        AssertWarningLogged("not byte-identical");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenTargetByteIdentical_KeepsTargetDeletesSourceAndUpdatesMetadata()
    {
        (Chapter chapter, string _, string sourcePath, string targetPath) = SetupConflict();
        byte[] identicalBytes = "identical-archive-bytes"u8.ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllBytesAsync(
            sourcePath,
            identicalBytes,
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            targetPath,
            identicalBytes,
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

        Assert.True(handled);
        Assert.False(File.Exists(sourcePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(sourcePath)!));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            identicalBytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                targetPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Series")
            );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(sourcePath, Arg.Any<ExtractedMetadata>());
        await _metadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenOriginalMissing_PreservesBoth()
    {
        (Chapter chapter, string originalPath, string sourcePath, string targetPath) =
            SetupConflict();
        // Deliberately do not create the original archive: its absence must never justify deleting
        // or overwriting either upscaled archive.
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
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("Leaving both files untouched");
        await _metadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenTargetMetadataUnreadable_PreservesBothWithoutReplacing()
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
        _metadataHandling
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult(true));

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
            "valid-source-bytes",
            await File.ReadAllTextAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "invalid-target-bytes",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("not byte-identical");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMetadataUnreadable_StillMovesArchive()
    {
        (Chapter chapter, string _, string sourcePath, string targetPath) = SetupConflict();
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
        AssertWarningLoggedWithException<InvalidDataException>(
            "Could not update metadata for upscaled chapter"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithRealCorruptCbz_StillMovesWithoutThrowing()
    {
        (Chapter chapter, string _, string sourcePath, string targetPath) = SetupConflict();
        byte[] corruptBytes = "not-a-zip-archive"u8.ToArray();
        await File.WriteAllBytesAsync(
            sourcePath,
            corruptBytes,
            TestContext.Current.CancellationToken
        );
        var realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );

        bool handled = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
            new GenericFileSystem(),
            realMetadata,
            _logger,
            chapter,
            sourcePath,
            targetPath,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.True(handled);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            corruptBytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedWithException<InvalidDataException>(
            "Could not update metadata for upscaled chapter"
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

    private void AssertWarningLoggedWithException<TException>(string fragment)
        where TException : Exception
    {
        _logger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains(fragment)),
                Arg.Is<Exception>(e => e is TException),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }
}
