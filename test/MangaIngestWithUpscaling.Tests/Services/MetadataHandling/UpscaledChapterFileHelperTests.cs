using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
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
        await File.WriteAllBytesAsync(
            path,
            "archive-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 5", "1")));
        ConfigureWriteWithConfirmedReadback(path);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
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
    public async Task EnsureSeriesMetadataAsync_WithoutLibraryRoot_RefusesAndPreservesBytes()
    {
        string path = Path.Combine(_tempDir, "rootless.cbz");
        byte[] bytes = "rootless-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("library root", result.Reason ?? string.Empty, StringComparison.Ordinal);
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenAlreadyCorrect_DoesNotWrite()
    {
        string path = Path.Combine(_tempDir, "chapter.cbz");
        await File.WriteAllBytesAsync(
            path,
            "archive-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Current Series", "Chapter 5", "5")));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "Current Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.AlreadyCorrect, result.Status);
        Assert.True(result.IsSatisfied);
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

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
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

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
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

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLoggedWithException<InvalidDataException>(
            "Could not update metadata for archive"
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

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            realMetadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Equal(
            corruptBytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedWithException<InvalidDataException>(
            "Could not update metadata for archive"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndVerifiedTargetExists_ReconcilesTarget()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series", ["Old Series"]);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("Old Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("Old Series", "Chapter 1", "1.0"),
            ValidUpscalerJson
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.Equal(targetPath, result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        ComicInfoReadResult targetMetadata = await metadataHandling.ReadComicInfoAsync(targetPath);
        Assert.True(targetMetadata.HasComicInfo);
        Assert.Equal("New Series", targetMetadata.Metadata.Series);
        Assert.Equal("Chapter 1", targetMetadata.Metadata.ChapterTitle);
        Assert.Equal("1.0", targetMetadata.Metadata.Number);
        ComicInfoReadResult originalMetadata = await metadataHandling.ReadComicInfoAsync(
            originalPath
        );
        Assert.Equal("Old Series", originalMetadata.Metadata.Series);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndOriginalMissing_PreservesTargetAndReturnsFalse()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, _, string sourcePath, string targetPath, _) = CreateAdoptionScenario(
            "New Series",
            ["Old Series"]
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("Old Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );
        byte[] targetBytesBefore = await File.ReadAllBytesAsync(
            targetPath,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            targetBytesBefore,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("could not be verified as this chapter's upscaled archive");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndPageStemsDiffer_PreservesTargetAndReturnsFalse()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series", ["Old Series"]);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("Old Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "003.webp"],
            ComicInfoXml("Old Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );
        byte[] targetBytesBefore = await File.ReadAllBytesAsync(
            targetPath,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            targetBytesBefore,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("page stems do not match");
        AssertWarningLogged("could not be verified as this chapter's upscaled archive");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndTargetCorrupt_PreservesTargetAndReturnsFalse()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series", ["Old Series"]);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("Old Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        byte[] corruptBytes = "not-a-zip-archive"u8.ToArray();
        await File.WriteAllBytesAsync(
            targetPath,
            corruptBytes,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            corruptBytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedWithException<InvalidDataException>(
            "could not be verified as this chapter's upscaled archive"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndOriginalIsPhysicalAliasOfTarget_PreservesTargetAndReturnsFalse()
    {
        var fileSystem = Substitute.For<IFileSystem>();
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        Directory.CreateDirectory(upscaledRoot);
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(notUpscaledRoot, upscaledRoot)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(targetPath, "adopted", TestContext.Current.CancellationToken);
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");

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
        string originalPath = chapter.NotUpscaledFullPath;
        Assert.True(File.Exists(originalPath));
        Assert.True(ArchiveFileSafety.IsProvenSameEntry(originalPath, targetPath));

        fileSystem.FileExists(sourcePath).Returns(false);
        fileSystem.FileExists(targetPath).Returns(true);

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            "adopted",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLoggedContainingAll(targetPath, originalPath);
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

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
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

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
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

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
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
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task MoveUpscaledFileWithReconciliation_WhenByteComparisonReadThrows_PreservesBothUnchanged()
    {
        // Regression guard: an unreadable archive makes File.OpenRead throw inside
        // FilesAreByteIdentical; the read-error path must return false (never throw, never treat
        // the files as identical) so neither archive is overwritten or deleted. The two files
        // hold identical bytes, so only the read failure can stop the merge path.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes are required.");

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
        UpscaledFileReconciliationResult result;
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

            result = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );
        }
        finally
        {
            File.SetUnixFileMode(targetPath, originalTargetMode);
        }

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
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
        _metadataHandling
            .ReadComicInfoAsync(targetPath)
            .Returns(
                Task.FromResult(
                    new ComicInfoReadResult(
                        true,
                        new ExtractedMetadata("New Series", "Chapter 1", "1")
                    )
                )
            );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.Equal(targetPath, result.FinalPath);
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
        _metadataHandling
            .ReadComicInfoAsync(targetPath)
            .Returns(
                Task.FromResult(
                    new ComicInfoReadResult(
                        true,
                        new ExtractedMetadata("New Series", "Chapter 1", "1")
                    )
                )
            );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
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
    public async Task MoveUpscaledFileWithReconciliation_WhenTargetMetadataUnreadableAndFilesByteIdentical_StillKeepsTargetDeletesSourceAndLogsWarning()
    {
        (Chapter chapter, string _, string sourcePath, string targetPath) = SetupConflict();
        byte[] identicalBytes = "valid-target-bytes"u8.ToArray();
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
            .Returns(
                Task.FromException<ExtractedMetadata>(
                    new InvalidDataException("corrupt target metadata")
                )
            );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            identicalBytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLoggedWithException<InvalidDataException>(
            "Could not update metadata for archive"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceAndTargetAreDirectorySymlinkAliases_PreservesPhysicalFileAndReturnsFalse()
    {
        (Chapter chapter, string _, string sourcePath, string targetPath) = SetupConflict();
        // Replace the real new-title directory with a symlink to the old-title directory so the
        // source and target paths resolve to the one physical archive.
        Directory.Delete(Path.GetDirectoryName(targetPath)!, recursive: true);
        if (
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(
                    Path.GetDirectoryName(targetPath)!,
                    Path.GetDirectoryName(sourcePath)!
                )
            )
        )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        byte[] onlyBytes = "only-physical-archive"u8.ToArray();
        await File.WriteAllBytesAsync(sourcePath, onlyBytes, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(targetPath));
        Assert.True(ArchiveFileSafety.IsProvenSameEntry(sourcePath, targetPath));
        string physicalPath = ArchiveFileSafety.ResolvePhysicalPath(targetPath);
        Assert.NotEqual(targetPath, physicalPath);
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(physicalPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(ArchiveFileSafety.IsProvenSameEntry(sourcePath, targetPath));
        Assert.Equal(
            onlyBytes,
            await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                physicalPath,
                Arg.Is<ExtractedMetadata>(m =>
                    m.Series == "New Series" && m.ChapterTitle == "Chapter 1"
                )
            );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(targetPath, Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("resolve to the same physical file");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceAndTargetAreFileSymlinkAliases_PreservesPhysicalFileAndReturnsFalse()
    {
        (Chapter chapter, string _, string sourcePath, string targetPath) = SetupConflict();
        byte[] onlyBytes = "only-physical-archive"u8.ToArray();
        await File.WriteAllBytesAsync(sourcePath, onlyBytes, TestContext.Current.CancellationToken);
        if (!TryCreateLink(() => File.CreateSymbolicLink(targetPath, sourcePath)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.True(File.Exists(targetPath));
        Assert.True(ArchiveFileSafety.IsProvenSameEntry(sourcePath, targetPath));
        string physicalPath = ArchiveFileSafety.ResolvePhysicalPath(targetPath);
        Assert.NotEqual(targetPath, physicalPath);
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(physicalPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.NotNull(new FileInfo(targetPath).LinkTarget);
        Assert.True(ArchiveFileSafety.IsProvenSameEntry(sourcePath, targetPath));
        Assert.Equal(
            onlyBytes,
            await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                physicalPath,
                Arg.Is<ExtractedMetadata>(m =>
                    m.Series == "New Series" && m.ChapterTitle == "Chapter 1"
                )
            );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(targetPath, Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("resolve to the same physical file");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task MoveUpscaledFileWithReconciliation_WhenDeletingByteIdenticalSourceFails_PreservesBothAndReturnsFalse()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes are required.");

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

        string sourceDirectory = Path.GetDirectoryName(sourcePath)!;
        string probe = Path.Combine(sourceDirectory, ".probe");
        await File.WriteAllTextAsync(probe, "probe", TestContext.Current.CancellationToken);
        UnixFileMode originalMode = File.GetUnixFileMode(sourceDirectory);
        UpscaledFileReconciliationResult result;
        try
        {
            File.SetUnixFileMode(sourceDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            bool deletionBlocked = false;
            try
            {
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                deletionBlocked = true;
            }

            Assert.SkipWhen(
                !deletionBlocked,
                "This user can still delete files from a read-only directory."
            );

            result = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );
        }
        finally
        {
            File.SetUnixFileMode(sourceDirectory, originalMode);
        }

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            identicalBytes,
            await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            identicalBytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("could not delete byte-identical source");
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

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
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
            "Could not update metadata for archive"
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

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                realMetadata,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            corruptBytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedWithException<InvalidDataException>(
            "Could not update metadata for archive"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithSourceLibraryRootOverride_MovesFromOldRootToCurrentRoot()
    {
        string oldRoot = Path.Combine(_tempDir, "old_upscaled");
        string currentRoot = Path.Combine(_tempDir, "current_upscaled");
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        var chapter = new Chapter
        {
            Id = 21,
            FileName = "chapter.cbz",
            RelativePath = Path.Combine("New Series", "chapter.cbz"),
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notUpscaledRoot,
                    UpscaledLibraryPath = currentRoot,
                },
            },
        };
        string sourcePath = Path.Combine(oldRoot, "Old Series", "chapter.cbz");
        string targetPath = Path.Combine(currentRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(chapter.NotUpscaledFullPath)!);
        await File.WriteAllTextAsync(
            chapter.NotUpscaledFullPath,
            "original",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            sourcePath,
            "upscaled-bytes",
            TestContext.Current.CancellationToken
        );
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", "Chapter 1", "1")));

        UpscaledFileReconciliationResult refused =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.Equal(UpscaledReconciliationStatus.Refused, refused.Status);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));

        UpscaledFileReconciliationResult moved =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                sourceLibraryRootOverride: oldRoot,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter,
                    extraRoots: [oldRoot]
                )
            );

        Assert.True(moved.IsSatisfied);
        Assert.Equal(targetPath, moved.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "upscaled-bytes",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CleanupEmptySourceDirectory_RemovesNestedEmptyParentsUpToLibraryRoot()
    {
        string notUpscaledRoot = Path.Combine(_tempDir, "nested-source-cleanup", "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "nested-source-cleanup", "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Old Title", "Volume", "Chapter 1.cbz"),
            Manga = new Manga
            {
                PrimaryTitle = "Old Title",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notUpscaledRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        string sourcePath = Path.Combine(notUpscaledRoot, chapter.RelativePath);
        string volumeDirectory = Path.GetDirectoryName(sourcePath)!;
        string titleDirectory = Path.GetDirectoryName(volumeDirectory)!;
        Directory.CreateDirectory(volumeDirectory);

        UpscaledChapterFileHelper.CleanupEmptySourceDirectory(chapter, sourcePath, _logger);

        // The whole nested empty chain below the library root is removed, not just the single
        // directory that held the chapter file, and the configured roots themselves survive.
        Assert.False(Directory.Exists(volumeDirectory));
        Assert.False(Directory.Exists(titleDirectory));
        Assert.True(Directory.Exists(notUpscaledRoot));
        Assert.True(Directory.Exists(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenCanonicalPathIsNull_ReturnsNotReconciled()
    {
        string committedPath = Path.Combine(_tempDir, "out.cbz");
        await File.WriteAllTextAsync(committedPath, "out", TestContext.Current.CancellationToken);
        var chapter = new Chapter
        {
            Id = 7,
            FileName = "chapter.cbz",
            RelativePath = Path.Combine("Series", "chapter.cbz"),
            Manga = new Manga
            {
                PrimaryTitle = "Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = null,
                },
            },
        };
        int reloads = 0;

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ =>
                {
                    reloads++;
                    return Task.CompletedTask;
                },
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("no current upscaled path or series title", result.Reason ?? string.Empty);
        Assert.Equal(1, reloads);
        Assert.True(File.Exists(committedPath));
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("path")]
    [InlineData("title")]
    public async Task ReconcileCommittedUpscaledOutput_WhenRefreshedRowLosesPathOrTitle_ReturnsNotReconciled(
        string lostField
    )
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(committedPath)!);
        await File.WriteAllTextAsync(committedPath, "out", TestContext.Current.CancellationToken);
        var library = new Library
        {
            NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
            UpscaledLibraryPath = upscaledRoot,
        };
        var chapter = new Chapter
        {
            Id = 8,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga { PrimaryTitle = "New Series", Library = library },
        };
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", null, null)));
        int reloads = 0;

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ =>
                {
                    reloads++;
                    if (reloads >= 2)
                    {
                        if (lostField == "path")
                        {
                            library.UpscaledLibraryPath = null;
                        }
                        else
                        {
                            chapter.Manga.PrimaryTitle = string.Empty;
                        }
                    }

                    return Task.CompletedTask;
                },
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("lost its upscaled path or series title", result.Reason ?? string.Empty);
        Assert.Equal(2, reloads);
        Assert.True(File.Exists(committedPath));
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenRowKeepsChanging_ReturnsNotReconciledAfterAttempts()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("Rel0", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(committedPath)!);
        await File.WriteAllTextAsync(committedPath, "out", TestContext.Current.CancellationToken);
        var chapter = new Chapter
        {
            Id = 9,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga
            {
                PrimaryTitle = "Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", null, null)));
        int reloads = 0;

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ =>
                {
                    if (reloads > 0)
                    {
                        chapter.RelativePath = Path.Combine($"Rel{reloads}", "chapter.cbz");
                    }

                    reloads++;
                    return Task.CompletedTask;
                },
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("kept changing", result.Reason ?? string.Empty);
        Assert.Contains("Rel6", result.Reason ?? string.Empty);
        Assert.Equal(8, reloads);
        Assert.True(File.Exists(Path.Combine(upscaledRoot, "Rel6", "chapter.cbz")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenTargetExistsWithDifferentBytes_ReturnsNotReconciledAndPreservesBoth()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string committedPath = Path.Combine(upscaledRoot, "Old Title", "chapter.cbz");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(committedPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            committedPath,
            "source-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            targetPath,
            "target-bytes",
            TestContext.Current.CancellationToken
        );
        var chapter = new Chapter
        {
            Id = 10,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("could not be moved", result.Reason ?? string.Empty);
        Assert.Equal(
            "source-bytes",
            await File.ReadAllTextAsync(committedPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "target-bytes",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("not byte-identical");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenSourceMissingAndTargetUnverified_ReturnsNotReconciled()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string committedPath = Path.Combine(upscaledRoot, "Old Title", "chapter.cbz");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(
            targetPath,
            "target-bytes",
            TestContext.Current.CancellationToken
        );
        var chapter = new Chapter
        {
            Id = 11,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("could not be moved", result.Reason ?? string.Empty);
        Assert.False(File.Exists(committedPath));
        Assert.Equal(
            "target-bytes",
            await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("could not be verified as this chapter's upscaled archive");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenSourceAndTargetArePhysicalAliases_ReturnsNotReconciledAndPreservesFile()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string oldDirectory = Path.Combine(upscaledRoot, "Old Title");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string committedPath = Path.Combine(oldDirectory, "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(oldDirectory);
        byte[] onlyBytes = "only-physical-archive"u8.ToArray();
        await File.WriteAllBytesAsync(
            committedPath,
            onlyBytes,
            TestContext.Current.CancellationToken
        );
        if (
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(Path.Combine(upscaledRoot, "New Series"), oldDirectory)
            )
        )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        var chapter = new Chapter
        {
            Id = 12,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("could not be moved", result.Reason ?? string.Empty);
        Assert.True(File.Exists(committedPath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            onlyBytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLogged("resolve to the same physical file");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceSymlinkAliasesOriginal_PreservesOriginalAndReturnsFalse()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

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
        string originalPath = chapter.NotUpscaledFullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        byte[] originalBytes = "original-archive-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(
            originalPath,
            originalBytes,
            TestContext.Current.CancellationToken
        );
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        if (!TryCreateLink(() => File.CreateSymbolicLink(sourcePath, originalPath)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        Assert.True(ArchiveFileSafety.IsProvenSameEntry(originalPath, sourcePath));
        Assert.False(File.Exists(targetPath));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.Null(result.FinalPath);
        Assert.True(File.Exists(originalPath));
        Assert.True(File.Exists(sourcePath));
        Assert.NotNull(new FileInfo(sourcePath).LinkTarget);
        Assert.False(File.Exists(targetPath));
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _metadataHandling
            .DidNotReceive()
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>());
        AssertWarningLogged(originalPath);
        AssertWarningLogged(sourcePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenTargetSymlinkAliasesOriginal_PreservesBothAndReturnsFalse()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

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
        string originalPath = chapter.NotUpscaledFullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        byte[] sharedBytes = "shared-archive-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(
            originalPath,
            sharedBytes,
            TestContext.Current.CancellationToken
        );
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllBytesAsync(
            sourcePath,
            sharedBytes,
            TestContext.Current.CancellationToken
        );
        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        if (!TryCreateLink(() => File.CreateSymbolicLink(targetPath, originalPath)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.True(ArchiveFileSafety.IsProvenSameEntry(originalPath, targetPath));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.Null(result.FinalPath);
        Assert.True(File.Exists(originalPath));
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.NotNull(new FileInfo(targetPath).LinkTarget);
        Assert.Equal(
            sharedBytes,
            await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            sharedBytes,
            await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLogged(originalPath);
        AssertWarningLogged(targetPath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenCanonicalPathSymlinkAliasesOriginal_ReturnsNotReconciledAndPreservesFiles()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string canonicalPath = Path.Combine(upscaledRoot, relativePath);
        var chapter = new Chapter
        {
            Id = 13,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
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
        string originalPath = chapter.NotUpscaledFullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        byte[] sharedBytes = "shared-archive-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(
            originalPath,
            sharedBytes,
            TestContext.Current.CancellationToken
        );
        Directory.CreateDirectory(Path.GetDirectoryName(committedPath)!);
        await File.WriteAllBytesAsync(
            committedPath,
            sharedBytes,
            TestContext.Current.CancellationToken
        );
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalPath)!);
        if (!TryCreateLink(() => File.CreateSymbolicLink(canonicalPath, originalPath)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.True(ArchiveFileSafety.IsProvenSameEntry(originalPath, canonicalPath));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("not verified as physically distinct", result.Reason ?? string.Empty);
        Assert.True(File.Exists(committedPath));
        Assert.True(File.Exists(canonicalPath));
        Assert.NotNull(new FileInfo(canonicalPath).LinkTarget);
        Assert.Equal(
            sharedBytes,
            await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            sharedBytes,
            await File.ReadAllBytesAsync(committedPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        AssertWarningLoggedContainingAll(originalPath, canonicalPath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndOwnedSeriesTitlesParameterCoversTargetSeries_ReconcilesTarget()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("Alt Series", "Chapter 1", "1.0"),
            ValidUpscalerJson
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                ownedSeriesTitles: ["Alt Series"],
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.Equal(targetPath, result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        ComicInfoReadResult targetMetadata = await metadataHandling.ReadComicInfoAsync(targetPath);
        Assert.True(targetMetadata.HasComicInfo);
        Assert.Equal("New Series", targetMetadata.Metadata.Series);
        Assert.Equal("Chapter 1", targetMetadata.Metadata.ChapterTitle);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("Unrelated Series")]
    [InlineData("")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndTargetSeriesNotOwned_PreservesTargetAndReturnsFalse(
        string targetSeries
    )
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("Old Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml(targetSeries, "Chapter 1", "1"),
            ValidUpscalerJson
        );
        byte[] targetBytesBefore = await File.ReadAllBytesAsync(
            targetPath,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            targetBytesBefore,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("series");
        AssertWarningLogged("could not be verified as this chapter's upscaled archive");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("Wrong Title", "1")]
    [InlineData("Chapter 1", "2")]
    [InlineData(null, "1")]
    [InlineData("Chapter 1", null)]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndTargetTitleOrNumberMismatch_PreservesTargetAndReturnsFalse(
        string? targetTitle,
        string? targetNumber
    )
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("New Series", targetTitle, targetNumber),
            ValidUpscalerJson
        );
        byte[] targetBytesBefore = await File.ReadAllBytesAsync(
            targetPath,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            targetBytesBefore,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("could not be verified as this chapter's upscaled archive");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndOriginalNumberCannotBeEstablished_PreservesTargetAndReturnsFalse()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(originalPath, ["001.jpg", "002.jpg"], ComicInfoXml("New Series", "Bonus", null));
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("New Series", "Bonus", "1"),
            ValidUpscalerJson
        );
        byte[] targetBytesBefore = await File.ReadAllBytesAsync(
            targetPath,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            targetBytesBefore,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("expected chapter number");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData(
        "{\"name\":\"\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":90}"
    )]
    [InlineData(
        "{\"name\":\"Profile\",\"upscalerMethod\":99,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":90}"
    )]
    [InlineData(
        "{\"name\":\"Profile\",\"upscalerMethod\":0,\"scalingFactor\":0,\"compressionFormat\":1,\"quality\":90}"
    )]
    [InlineData(
        "{\"name\":\"Profile\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":99,\"quality\":90}"
    )]
    [InlineData(
        "{\"name\":\"Profile\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":-1}"
    )]
    [InlineData(
        "{\"name\":\"Profile\",\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":90}"
    )]
    [InlineData("{\"name\":\"Profile\",\"upscalerMethod\":0,\"scalingFactor\":2,\"quality\":90}")]
    [InlineData(
        "{\"name\":\"Profile\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1}"
    )]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndTargetUpscalerMarkerInvalid_PreservesTargetAndReturnsFalse(
        string? upscalerJson
    )
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("New Series", "Chapter 1", "1"),
            upscalerJson
        );
        byte[] targetBytesBefore = await File.ReadAllBytesAsync(
            targetPath,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            targetBytesBefore,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("upscaler.json");
    }

    [Theory]
    [Trait("Category", "Unit")]
    // null expectedFailureReason: the failure message carries parser detail, so only its prefix
    // is asserted.
    [InlineData(null, false, "upscaler.json entry is missing")]
    [InlineData("", false, null)]
    [InlineData("null", false, "upscaler.json deserialized to null")]
    [InlineData("not-json", false, null)]
    [InlineData(
        """{"name":"","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90}""",
        false,
        "upscaler.json has an empty Name"
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":99,"scalingFactor":2,"compressionFormat":1,"quality":90}""",
        false,
        "upscaler.json has an undefined UpscalerMethod"
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":0,"compressionFormat":1,"quality":90}""",
        false,
        "upscaler.json has a non-positive ScalingFactor"
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":99,"quality":90}""",
        false,
        "upscaler.json has an undefined CompressionFormat"
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":-1}""",
        false,
        "upscaler.json has a negative Quality"
    )]
    // A required DTO property missing from the marker: deserialization fails before the rules run.
    [InlineData(
        """{"name":"P","scalingFactor":2,"compressionFormat":1,"quality":90}""",
        false,
        null
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90}""",
        true,
        ""
    )]
    public void TryReadUpscalerProfileMarker_EnforcesTheLegacyRootRulesDirectly(
        string? upscalerJson,
        bool expectedValid,
        string? expectedFailureReason
    )
    {
        string cbzPath = Path.Combine(
            _tempDir,
            "marker-rules-" + Guid.NewGuid().ToString("N")[..8] + ".cbz"
        );
        CreateCbz(cbzPath, ["001.jpg"], comicInfoXml: null, upscalerJson);

        bool valid = UpscaledChapterFileHelper.TryReadUpscalerProfileMarker(
            cbzPath,
            out UpscalerProfileJsonDto? profile,
            out string failureReason
        );

        Assert.Equal(expectedValid, valid);
        if (expectedValid)
        {
            Assert.NotNull(profile);
            Assert.Equal("P", profile!.Name);
            Assert.Equal(UpscalerMethod.MangaJaNai, profile.UpscalerMethod);
            Assert.Equal(2, profile.ScalingFactor);
            Assert.Equal(CompressionFormat.Png, profile.CompressionFormat);
            Assert.Equal(90, profile.Quality);
        }
        else
        {
            Assert.Null(profile);
            if (expectedFailureReason is null)
            {
                Assert.StartsWith(
                    "upscaler.json could not be parsed as a valid profile",
                    failureReason
                );
            }
            else
            {
                Assert.Equal(expectedFailureReason, failureReason);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryReadUpscalerProfileMarker_WhenTheArchiveCarriesTwoMarkerEntries_ReportsTheDuplicate()
    {
        string cbzPath = Path.Combine(_tempDir, "duplicate-marker.cbz");
        using (FileStream stream = File.Create(cbzPath))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            for (int index = 0; index < 2; index++)
            {
                ZipArchiveEntry entry = archive.CreateEntry("upscaler.json");
                using Stream entryStream = entry.Open();
                entryStream.Write(Encoding.UTF8.GetBytes(ValidUpscalerJson));
            }
        }

        Assert.False(
            UpscaledChapterFileHelper.TryReadUpscalerProfileMarker(
                cbzPath,
                out UpscalerProfileJsonDto? profile,
                out string failureReason
            )
        );
        Assert.Null(profile);
        Assert.Equal("archive contains multiple upscaler.json entries", failureReason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndTargetHasDuplicatePageStems_PreservesTargetAndReturnsFalse()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.jpg", "001.webp", "002.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );
        byte[] targetBytesBefore = await File.ReadAllBytesAsync(
            targetPath,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            targetBytesBefore,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("duplicate page stem");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndCompetingCandidateExists_PreservesBothAndReturnsFalse()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string legacyRelative = Path.Combine("Legacy", "chapter.cbz");
        string canonicalRelative = ChapterArchivePath.Relative("New Series", "chapter.cbz");
        string originalPath = Path.Combine(notUpscaledRoot, legacyRelative);
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string currentCandidatePath = Path.Combine(upscaledRoot, legacyRelative);
        string targetPath = Path.Combine(upscaledRoot, canonicalRelative);
        var chapter = new Chapter
        {
            FileName = "chapter.cbz",
            RelativePath = legacyRelative,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                OtherTitles = [new MangaAlternativeTitle { Title = "Old Series" }],
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notUpscaledRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(currentCandidatePath)!);
        CreateCbz(
            currentCandidatePath,
            ["001.webp", "002.webp"],
            ComicInfoXml("New Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("New Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );
        byte[] candidateBytesBefore = await File.ReadAllBytesAsync(
            currentCandidatePath,
            TestContext.Current.CancellationToken
        );
        byte[] targetBytesBefore = await File.ReadAllBytesAsync(
            targetPath,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            candidateBytesBefore,
            await File.ReadAllBytesAsync(
                currentCandidatePath,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(
            targetBytesBefore,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("both expected candidate paths exist");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMissingAndTargetOutsideExpectedPath_PreservesTargetAndReturnsFalse()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, _, string upscaledRoot) =
            CreateAdoptionScenario("New Series");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        string targetPath = Path.Combine(upscaledRoot, "Other", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("New Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );
        byte[] targetBytesBefore = await File.ReadAllBytesAsync(
            targetPath,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(
            targetBytesBefore,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("not at the chapter's expected upscaled path");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenTargetByteIdenticalWithRealMetadata_DeletesSourceBeforeUpdatingTarget()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, _, string sourcePath, string targetPath, _) = CreateAdoptionScenario(
            "New Series"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("Old Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.Copy(targetPath, sourcePath);

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.Equal(targetPath, result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(sourcePath)!));
        Assert.True(File.Exists(targetPath));
        ComicInfoReadResult targetMetadata = await metadataHandling.ReadComicInfoAsync(targetPath);
        Assert.True(targetMetadata.HasComicInfo);
        Assert.Equal("New Series", targetMetadata.Metadata.Series);
        Assert.Equal("Chapter 1", targetMetadata.Metadata.ChapterTitle);
        Assert.Equal("1", targetMetadata.Metadata.Number);
        Assert.Empty(
            Directory.GetFiles(_tempDir, ".miwu-delete-*.tmp", SearchOption.AllDirectories)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenReloadThrows_ReturnsNotReconciledAndPreservesFile()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(committedPath)!);
        await File.WriteAllTextAsync(
            committedPath,
            "committed-bytes",
            TestContext.Current.CancellationToken
        );
        var chapter = new Chapter
        {
            Id = 21,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => throw new InvalidOperationException("reload failed"),
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("failed unexpectedly", result.Reason ?? string.Empty);
        Assert.True(File.Exists(committedPath));
        Assert.Equal(
            "committed-bytes",
            await File.ReadAllTextAsync(committedPath, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedWithException<InvalidOperationException>("was not reconciled");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenMoveThrows_ReturnsNotReconciledAndPreservesOutput()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string committedPath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string canonicalPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(committedPath)!);
        await File.WriteAllTextAsync(
            committedPath,
            "committed-bytes",
            TestContext.Current.CancellationToken
        );
        var chapter = new Chapter
        {
            Id = 22,
            FileName = "chapter.cbz",
            RelativePath = Path.Combine("New Series", "chapter.cbz"),
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem
            .When(x => x.Move(Arg.Any<string>(), Arg.Any<string>(), false))
            .Do(_ => throw new IOException("disk full"));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                fileSystem,
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Contains("failed unexpectedly", result.Reason ?? string.Empty);
        Assert.True(File.Exists(committedPath));
        Assert.False(File.Exists(canonicalPath));
        AssertWarningLoggedWithException<IOException>("was not reconciled");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenWriteThrows_ReturnsFailedAndPreservesBytes()
    {
        string path = Path.Combine(_tempDir, "write-throw.cbz");
        byte[] originalBytes = "original-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(path, originalBytes, TestContext.Current.CancellationToken);
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        _metadataHandling
            .When(m => m.WriteComicInfoAsync(path, Arg.Any<ExtractedMetadata>()))
            .Do(_ => throw new IOException("write failed"));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("write failed", result.Reason ?? string.Empty);
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedWithException<IOException>("Could not update metadata for archive");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenWriteTaskIsNull_ReturnsFailedNotUpdated()
    {
        string path = Path.Combine(_tempDir, "write-null-task.cbz");
        byte[] originalBytes = "original-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(path, originalBytes, TestContext.Current.CancellationToken);
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        _metadataHandling
            .WriteComicInfoAsync(path, Arg.Any<ExtractedMetadata>())
            .Returns((Task)null!);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("no task", result.Reason ?? string.Empty);
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenSourceMetadataWriteThrows_StillMovesButReturnsNeedsRecovery()
    {
        (Chapter chapter, string _, string sourcePath, string targetPath) = SetupConflict();
        byte[] bytes = "valid-source-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(sourcePath, bytes, TestContext.Current.CancellationToken);
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        _metadataHandling
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => throw new IOException("source metadata write failed"));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(targetPath, result.RecoveryPath);
        Assert.Contains("metadata failed", result.Reason ?? string.Empty);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenCaseVariantFilesBothExistWithDifferentBytes_PreservesBothUnchanged()
    {
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled_case");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled_case");
        Directory.CreateDirectory(notUpscaledRoot);
        string seriesDirectory = Path.Combine(upscaledRoot, "Series");
        Directory.CreateDirectory(seriesDirectory);
        string sourcePath = Path.Combine(seriesDirectory, "chapter.cbz");
        string targetPath = Path.Combine(seriesDirectory, "Chapter.cbz");
        byte[] sourceBytes = "source-lowercase-bytes"u8.ToArray();
        byte[] targetBytes = "target-uppercase-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(
            sourcePath,
            sourceBytes,
            TestContext.Current.CancellationToken
        );
        if (File.Exists(targetPath))
        {
            Assert.Skip("This filesystem cannot hold distinct case-variant entries.");
        }

        await File.WriteAllBytesAsync(
            targetPath,
            targetBytes,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(
            PathIdentity.Different,
            ArchiveFileSafety.ClassifyPathIdentity(sourcePath, targetPath)
        );
        var chapter = new Chapter
        {
            Id = 41,
            FileName = "Chapter.cbz",
            RelativePath = Path.Combine("Series", "Chapter.cbz"),
            Manga = new Manga
            {
                PrimaryTitle = "Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notUpscaledRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "Series",
                TestContext.Current.CancellationToken,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            sourceBytes,
            await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            targetBytes,
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _metadataHandling
            .DidNotReceive()
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoveUpscaledFileWithReconciliation_WhenPathAliasesAnotherChaptersOriginal_RefusesAndPreservesAll(
        bool aliasTarget
    )
    {
        string otherOriginalPath = Path.Combine(
            _tempDir,
            "other_original",
            "Other Series",
            "chapter.cbz"
        );
        string upscaledRoot = Path.Combine(_tempDir, "guard_upscaled");
        string seriesDirectory = Path.Combine(upscaledRoot, "Series");
        Directory.CreateDirectory(Path.GetDirectoryName(otherOriginalPath)!);
        Directory.CreateDirectory(seriesDirectory);
        byte[] originalBytes = "other-chapter-original-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(
            otherOriginalPath,
            originalBytes,
            TestContext.Current.CancellationToken
        );
        string sourcePath = Path.Combine(seriesDirectory, "chapter.cbz");
        string targetPath = Path.Combine(seriesDirectory, "chapter-target.cbz");
        byte[] upscaledBytes = "own-upscaled-bytes"u8.ToArray();
        string normalPath = aliasTarget ? sourcePath : targetPath;
        string linkPath = aliasTarget ? targetPath : sourcePath;
        await File.WriteAllBytesAsync(
            normalPath,
            upscaledBytes,
            TestContext.Current.CancellationToken
        );
        if (!TryCreateLink(() => File.CreateSymbolicLink(linkPath, otherOriginalPath)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.True(ArchiveFileSafety.IsProvenSameEntry(linkPath, otherOriginalPath));
        var chapter = new Chapter
        {
            Id = 77,
            FileName = "chapter.cbz",
            RelativePath = Path.Combine("Series", "chapter.cbz"),
            Manga = new Manga
            {
                PrimaryTitle = "Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "guard_not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(999, otherOriginalPath)],
            isComplete: true,
            failureReason: null,
            libraryRoots:
            [
                chapter.Manga.Library.NotUpscaledLibraryPath,
                chapter.Manga.Library.UpscaledLibraryPath,
            ]
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "Series",
                TestContext.Current.CancellationToken,
                protectedOriginals: index
            );

        Assert.False(result.IsSatisfied);
        Assert.True(
            result.Status
                is UpscaledReconciliationStatus.Refused
                    or UpscaledReconciliationStatus.NeedsRecovery
        );
        Assert.Null(result.FinalPath);
        Assert.True(File.Exists(otherOriginalPath));
        Assert.True(File.Exists(normalPath));
        Assert.True(File.Exists(linkPath));
        Assert.NotNull(new FileInfo(linkPath).LinkTarget);
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(otherOriginalPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            upscaledBytes,
            await File.ReadAllBytesAsync(normalPath, TestContext.Current.CancellationToken)
        );
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _metadataHandling
            .DidNotReceive()
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WhenOwnedSeriesTitlesParameterOmitsChapterTitle_StillAdoptsChapterPrimaryTitleTarget()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.webp", "002.webp"],
            ComicInfoXml("New Series", "Chapter 1", "1.0"),
            ValidUpscalerJson
        );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                ownedSeriesTitles: ["Some Other Title"],
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.AlreadySatisfied, result.Status);
        Assert.Equal(targetPath, result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenMetadataWriteFails_ReturnsNeedsRecovery()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string canonicalPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalPath)!);
        await File.WriteAllBytesAsync(
            canonicalPath,
            "archive-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        var chapter = new Chapter
        {
            Id = 31,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        _metadataHandling
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => throw new IOException("metadata write failed"));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                canonicalPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        Assert.Equal(canonicalPath, result.RecoveryPath);
        Assert.Contains("metadata", result.Reason ?? string.Empty);
        Assert.Contains("metadata write failed", result.Reason ?? string.Empty);
        Assert.True(File.Exists(canonicalPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenCanonicalOutputIsMissing_ReturnsNeedsRecovery()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string canonicalPath = Path.Combine(upscaledRoot, relativePath);
        var chapter = new Chapter
        {
            Id = 32,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", null, null)));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                canonicalPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.Null(result.FinalPath);
        // The canonical path holds no archive, so no preserved artifact may be named as the
        // recovery path.
        Assert.Null(result.RecoveryPath);
        Assert.Contains("missing at the chapter's canonical path", result.Reason ?? string.Empty);
        Assert.False(File.Exists(canonicalPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenOutputIsAlreadyCanonicalAndMetadataCorrect_ReturnsAlreadySatisfied()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string canonicalPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalPath)!);
        await File.WriteAllBytesAsync(
            canonicalPath,
            "archive-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        var chapter = new Chapter
        {
            Id = 33,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", null, null)));

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                canonicalPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.AlreadySatisfied, result.Status);
        Assert.Equal(canonicalPath, result.FinalPath);
        await _metadataHandling
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WhenCanonicalMetadataIsUpdated_ReturnsSuccess()
    {
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string canonicalPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalPath)!);
        await File.WriteAllBytesAsync(
            canonicalPath,
            "archive-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        var chapter = new Chapter
        {
            Id = 34,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    NotUpscaledLibraryPath = Path.Combine(_tempDir, "not_upscaled"),
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        ConfigureWriteWithConfirmedReadback(canonicalPath);

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                canonicalPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                reloadProtectedOriginalsAsync: VersionedOriginalArchiveIndexTestHelper.AsyncLoaderFor(
                    chapter
                )
            );

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.Equal(canonicalPath, result.FinalPath);
        await _metadataHandling
            .Received(1)
            .WriteComicInfoAsync(
                canonicalPath,
                Arg.Is<ExtractedMetadata>(m => m.Series == "New Series")
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_SerializesOnLibraryGateWithConcurrentMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Path.Combine(_tempDir, "serialize-a-not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "serialize-z_upscaled");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relative = Path.Combine("Series", "chapter.cbz");
        var chapter = new Chapter
        {
            Id = 101,
            FileName = "chapter.cbz",
            RelativePath = relative,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        string originalPath = Path.Combine(notRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "original", ct);
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "upscaled-bytes", ct);
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", "Chapter 1", "1")));

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [notRoot, upscaledRoot],
            ct
        );
        Task<UpscaledFileReconciliationResult> moveTask =
            UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                metadata,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                ct,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(notRoot, expected: 2, ct);
        Assert.False(moveTask.IsCompleted);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(sourcePath, ct));

        held.Dispose();

        UpscaledFileReconciliationResult result = await moveTask.WaitAsync(
            TimeSpan.FromSeconds(10),
            ct
        );
        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.Equal(targetPath, result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(targetPath, ct));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_StalePreEpochSnapshotRefusesAndFreshLoaderUnderGateSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Path.Combine(_tempDir, "stale-a-not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "stale-z_upscaled");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relative = Path.Combine("Series", "chapter.cbz");
        var chapter = new Chapter
        {
            Id = 102,
            FileName = "chapter.cbz",
            RelativePath = relative,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        string originalPath = Path.Combine(notRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "original", ct);
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "upscaled-bytes", ct);
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", "Chapter 1", "1")));

        OriginalArchiveIndex staleSnapshot = VersionedOriginalArchiveIndexTestHelper.Create(
            chapter
        );
        LibraryArchiveMutationGate.MarkLibraryMutated([notRoot, upscaledRoot]);
        long versionAfterEpoch = MutationGateTestSupport.Version([notRoot, upscaledRoot]);

        UpscaledFileReconciliationResult refused =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                metadata,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                ct,
                protectedOriginals: staleSnapshot,
                freshOriginalsLoader: null
            );

        Assert.False(refused.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Refused, refused.Status);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.Equal(versionAfterEpoch, MutationGateTestSupport.Version([notRoot, upscaledRoot]));
        Assert.False(staleSnapshot.GetMutationStaleReason() is null);
        Assert.True(staleSnapshot.IsStale);

        UpscaledFileReconciliationResult fresh =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                metadata,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                ct,
                protectedOriginals: staleSnapshot,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.True(fresh.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, fresh.Status);
        Assert.False(File.Exists(sourcePath));
        Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(targetPath, ct));
        Assert.True(MutationGateTestSupport.Version([notRoot, upscaledRoot]) > versionAfterEpoch);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithoutTrustworthyVersionedIndexRefusesFailClosed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Path.Combine(_tempDir, "failclosed-a-not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "failclosed-z_upscaled");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relative = Path.Combine("Series", "chapter.cbz");
        var chapter = new Chapter
        {
            Id = 103,
            FileName = "chapter.cbz",
            RelativePath = relative,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        string originalPath = Path.Combine(notRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "original", ct);
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "upscaled-bytes", ct);
        var metadata = Substitute.For<IMetadataHandlingService>();
        long versionBefore = MutationGateTestSupport.Version([notRoot, upscaledRoot]);

        OriginalArchiveIndex unversioned = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(chapter.Id, originalPath),
        ]);
        OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, originalPath)],
            isComplete: false,
            failureReason: "database unavailable",
            libraryRoots: [notRoot, upscaledRoot]
        );

        (
            OriginalArchiveIndex? Snapshot,
            FreshOriginalArchiveIndexLoader? Loader,
            string Label
        )[] cases =
        [
            (null, null, "missing snapshot and loader"),
            (unversioned, null, "unversioned snapshot"),
            (incomplete, null, "incomplete snapshot"),
            (null, _ => Task.FromResult(unversioned), "loader returning unversioned index"),
        ];

        foreach (
            (
                OriginalArchiveIndex? snapshot,
                FreshOriginalArchiveIndexLoader? loader,
                string label
            ) in cases
        )
        {
            UpscaledFileReconciliationResult result =
                await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                    new GenericFileSystem(),
                    metadata,
                    _logger,
                    chapter,
                    sourcePath,
                    targetPath,
                    "New Series",
                    ct,
                    protectedOriginals: snapshot,
                    freshOriginalsLoader: loader
                );

            Assert.False(result.IsSatisfied);
            Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
            Assert.Contains(
                "original archive index",
                result.Reason ?? string.Empty,
                StringComparison.OrdinalIgnoreCase
            );
            Assert.True(File.Exists(sourcePath), label);
            Assert.False(File.Exists(targetPath), label);
            Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(sourcePath, ct));
            Assert.Equal(versionBefore, MutationGateTestSupport.Version([notRoot, upscaledRoot]));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_CompletedMutationPublishesVersionWhileGateHeldAndNoOpDoesNotBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Path.Combine(_tempDir, "version-a-not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "version-z_upscaled");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relative = Path.Combine("Series", "chapter.cbz");
        var chapter = new Chapter
        {
            Id = 104,
            FileName = "chapter.cbz",
            RelativePath = relative,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        string originalPath = Path.Combine(notRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "original", ct);
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "upscaled-bytes", ct);

        var metadata = Substitute.For<IMetadataHandlingService>();
        var writeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var allowWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        ExtractedMetadata? written = null;
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(async call =>
            {
                written = call.ArgAt<ExtractedMetadata>(1);
                writeStarted.TrySetResult();
                await allowWrite.Task.WaitAsync(ct);
            });
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(_ =>
                Task.FromResult(
                    written is null
                        ? default(ComicInfoReadResult)
                        : new ComicInfoReadResult(true, written)
                )
            );

        OriginalArchiveIndex preSnapshot = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        long before = MutationGateTestSupport.Version([notRoot, upscaledRoot]);

        Task<UpscaledFileReconciliationResult> task = Task.Run(() =>
            UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                metadata,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                ct,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            )
        );
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(before, MutationGateTestSupport.Version([notRoot, upscaledRoot]));
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(notRoot));

        Task<LibraryMutationBatch> waiterTask = Task.Run(async () =>
            await LibraryArchiveMutationGate.AcquireBatchAsync([notRoot, upscaledRoot], ct)
        );
        await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(notRoot, expected: 2, ct);
        Assert.False(waiterTask.IsCompleted);

        allowWrite.TrySetResult();
        UpscaledFileReconciliationResult result = await task.WaitAsync(
            TimeSpan.FromSeconds(10),
            ct
        );
        long observedByWaiter;
        await using (
            LibraryMutationBatch waiter = await waiterTask.WaitAsync(TimeSpan.FromSeconds(10), ct)
        )
        {
            observedByWaiter = MutationGateTestSupport.Version([notRoot, upscaledRoot]);
        }

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.True(observedByWaiter > before);
        Assert.NotNull(preSnapshot.GetMutationStaleReason());

        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", "Chapter 1", "1")));
        long beforeNoOp = MutationGateTestSupport.Version([notRoot, upscaledRoot]);
        UpscaledFileReconciliationResult noOp =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                metadata,
                _logger,
                chapter,
                targetPath,
                targetPath,
                "New Series",
                ct,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.True(noOp.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.AlreadySatisfied, noOp.Status);
        Assert.Equal(beforeNoOp, MutationGateTestSupport.Version([notRoot, upscaledRoot]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_BoundaryRefusalLeavesNoCreatedTargetDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Path.Combine(_tempDir, "stray-a-not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "stray-z_upscaled");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relative = Path.Combine("Series", "chapter.cbz");
        var chapter = new Chapter
        {
            Id = 105,
            FileName = "chapter.cbz",
            RelativePath = relative,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        string originalPath = Path.Combine(notRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "original", ct);
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "upscaled-bytes", ct);
        Assert.False(Directory.Exists(targetDirectory));

        var metadata = Substitute.For<IMetadataHandlingService>();
        ExtractedMetadata? written = null;
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(call =>
            {
                written = call.ArgAt<ExtractedMetadata>(1);
                // A completed external mutation epoch invalidates the index between the helper's
                // metadata step and the boundary-held move.
                LibraryArchiveMutationGate.MarkLibraryMutated([notRoot, upscaledRoot]);
            });
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(_ =>
                Task.FromResult(
                    written is null
                        ? default(ComicInfoReadResult)
                        : new ComicInfoReadResult(true, written)
                )
            );

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                metadata,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                ct,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.False(result.IsSatisfied);
        Assert.Null(result.FinalPath);
        Assert.False(Directory.Exists(targetDirectory));
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(sourcePath, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithLibraryRootsMarksLibraryMutationVersionOnlyWhenWriteOccurs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Path.Combine(_tempDir, "ensure-a-not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "ensure-z_upscaled");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relative = Path.Combine("Series", "chapter.cbz");
        var chapter = new Chapter
        {
            Id = 106,
            FileName = "chapter.cbz",
            RelativePath = relative,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        string originalPath = Path.Combine(notRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "original", ct);
        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(targetPath, "target-bytes", ct);

        string[] libraryRoots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        ConfigureWriteWithConfirmedReadback(targetPath);
        long before = MutationGateTestSupport.Version(libraryRoots);

        MetadataEnsureResult updated = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            targetPath,
            "New Series",
            ct,
            protectedOriginals: index,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            libraryRoots: libraryRoots,
            heldLibraryMutationBatch: null,
            freshOriginalsLoader: null
        );

        Assert.Equal(MetadataEnsureStatus.Updated, updated.Status);
        long afterWrite = MutationGateTestSupport.Version(libraryRoots);
        Assert.True(afterWrite > before);
        Assert.NotNull(index.GetMutationStaleReason());

        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", "Chapter 1", "1")));
        OriginalArchiveIndex freshIndex = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        MetadataEnsureResult noOp = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadataHandling,
            _logger,
            targetPath,
            "New Series",
            ct,
            protectedOriginals: freshIndex,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            libraryRoots: libraryRoots,
            heldLibraryMutationBatch: null,
            freshOriginalsLoader: null
        );

        Assert.Equal(MetadataEnsureStatus.AlreadyCorrect, noOp.Status);
        Assert.Equal(afterWrite, MutationGateTestSupport.Version(libraryRoots));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_DuplicateCleanupAdvancesLibraryMutationVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Path.Combine(_tempDir, "dup-a-not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "dup-z_upscaled");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relative = Path.Combine("New Series", "chapter.cbz");
        var chapter = new Chapter
        {
            Id = 107,
            FileName = "chapter.cbz",
            RelativePath = relative,
            Manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notRoot,
                    UpscaledLibraryPath = upscaledRoot,
                },
            },
        };
        string originalPath = Path.Combine(notRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "original", ct);
        string sourcePath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        string targetPath = Path.Combine(upscaledRoot, "New Series", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllTextAsync(sourcePath, "identical-bytes", ct);
        await File.WriteAllTextAsync(targetPath, "identical-bytes", ct);
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", "Chapter 1", "1")));
        long before = MutationGateTestSupport.Version([notRoot, upscaledRoot]);

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                new GenericFileSystem(),
                metadata,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                ct,
                freshOriginalsLoader: VersionedOriginalArchiveIndexTestHelper.FreshLoaderFor(
                    chapter
                )
            );

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(MutationGateTestSupport.Version([notRoot, upscaledRoot]) > before);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryVerifyAdoptableTargetAsync_WhenTokenCanceledBeforeOrDuringVerification_ThrowsOperationCanceled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fileSystem = new GenericFileSystem();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series", ["Old Series"]);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.jpg", "002.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        CreateCbz(
            targetPath,
            ["001.png", "002.png"],
            ComicInfoXml("New Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );
        byte[] targetBytes = await File.ReadAllBytesAsync(targetPath, ct);

        using (var preCanceled = new CancellationTokenSource())
        {
            preCanceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                    fileSystem,
                    CreateRealMetadataHandling(),
                    _logger,
                    chapter,
                    sourcePath,
                    targetPath,
                    "New Series",
                    ["Old Series"],
                    preCanceled.Token
                )
            );
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .ReadComicInfoAsync(originalPath)
            .Returns(_ =>
                Task.FromResult(
                    new ComicInfoReadResult(
                        true,
                        new ExtractedMetadata("New Series", "Chapter 1", "1")
                    )
                )
            );
        metadata
            .ReadComicInfoAsync(targetPath)
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromException<ComicInfoReadResult>(
                    new OperationCanceledException(cancellation.Token)
                );
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                fileSystem,
                metadata,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                ["Old Series"],
                cancellation.Token
            )
        );

        Assert.True(cancellation.IsCancellationRequested);
        Assert.False(File.Exists(sourcePath));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryVerifyAdoptableTargetAsync_WhenMarkerMissingAndPagesStructurallyCorrupt_ReportsMarkerFailureFirst()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series", ["Old Series"]);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(
            originalPath,
            ["001.png", "002.png"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        using (ZipArchive archive = ZipFile.Open(targetPath, ZipArchiveMode.Create))
        {
            using (Stream entry = archive.CreateEntry("ComicInfo.xml").Open())
            {
                entry.Write(Encoding.UTF8.GetBytes(ComicInfoXml("New Series", "Chapter 1", "1")));
            }

            using (Stream entry = archive.CreateEntry("001.png").Open())
            {
                entry.Write(StructuralImageFixtures.Valid(".png", 1));
            }

            using (Stream entry = archive.CreateEntry("002.png").Open())
            {
                entry.Write(StructuralImageFixtures.TruncatedMidPayload(".png", 2));
            }
        }

        (bool verified, string? reason) =
            await UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                ["Old Series"],
                ct
            );

        Assert.False(verified);
        Assert.NotNull(reason);
        Assert.Contains("upscaler.json", reason!, StringComparison.Ordinal);
        Assert.DoesNotContain("unusable pages", reason, StringComparison.Ordinal);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
    }

    public static IEnumerable<object[]> RealEncoderImageAssets =>
        [
            new object[] { "real.png", ".png" },
            new object[] { "real-baseline.jpg", ".jpg" },
            new object[] { "real-progressive.jpg", ".jpg" },
            new object[] { "real.webp", ".webp" },
            new object[] { "real-animated.webp", ".webp" },
            new object[] { "real.avif", ".avif" },
            new object[] { "real.tiff", ".tiff" },
            new object[] { "real.bmp", ".bmp" },
        ];

    [Theory]
    [MemberData(nameof(RealEncoderImageAssets))]
    [Trait("Category", "Unit")]
    public async Task TryVerifyAdoptableTargetAsync_WhenTargetIsRealEncoderOutput_Passes(
        string assetFileName,
        string extension
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] realAssetBytes = LoadRealImageAsset(assetFileName);
        Assert.NotEmpty(realAssetBytes);

        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (
            Chapter chapter,
            string originalPath,
            string sourcePath,
            string targetPath,
            string upscaledRoot
        ) = CreateAdoptionScenario("New Series", ["Old Series"]);

        CreateAssetCbz(
            originalPath,
            "001.png",
            LoadRealImageAsset("real.png"),
            ComicInfoXml("Old Series", "Chapter 1", "1")
        );
        CreateAssetCbz(
            targetPath,
            $"001{extension}",
            realAssetBytes,
            ComicInfoXml("New Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );

        OriginalArchiveIndex protectedOriginals = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, originalPath)],
            libraryRoots: [Path.Combine(_tempDir, "not_upscaled"), upscaledRoot]
        );

        (bool verified, string? reason) =
            await UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                ["Old Series"],
                ct,
                protectedOriginals: protectedOriginals
            );

        Assert.True(verified, $"real encoder output '{assetFileName}' should verify: {reason}");
        Assert.Null(reason);
    }

    private OriginalArchiveIndex CreateVersionedIndex() =>
        OriginalArchiveIndex.FromEntries([], libraryRoots: [_tempDir]);

    private void ConfigureWriteWithConfirmedReadback(string path)
    {
        ExtractedMetadata? written = null;
        _metadataHandling
            .When(m => m.WriteComicInfoAsync(path, Arg.Any<ExtractedMetadata>()))
            .Do(call =>
            {
                written = call.Arg<ExtractedMetadata>();
                File.AppendAllText(path, "updated-metadata");
            });
        _metadataHandling
            .ReadComicInfoAsync(path)
            .Returns(_ =>
                Task.FromResult(
                    written is null
                        ? default(ComicInfoReadResult)
                        : new ComicInfoReadResult(true, written)
                )
            );
    }

    private const string ValidUpscalerJson =
        "{\"name\":\"MangaJaNai 2x\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":90}";

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithPreserveFlagAndHeldBatch_LeavesSnapshotCurrentOnVerifiedMove()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series");
        CreateCbz(originalPath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        CreateCbz(sourcePath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                heldLibraryBatch: held,
                preserveProtectedOriginalsOnVerifiedSuccess: true
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.Equal(targetPath, result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.False(index.IsStale);
        Assert.Null(index.GetMutationStaleReason());
        Assert.False(held.IsDisposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithoutPreserveFlag_InvalidatesSnapshotOnVerifiedMove()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, string originalPath, string sourcePath, string targetPath, _) =
            CreateAdoptionScenario("New Series");
        CreateCbz(originalPath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        CreateCbz(sourcePath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                heldLibraryBatch: held
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(index.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WithHeldBatchAtCanonicalMatchingOutput_SucceedsWithoutReacquiringGate()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(committedPath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        CreateCbz(
            Path.Combine(notUpscaledRoot, relativePath),
            ["001.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        var chapter = new Chapter
        {
            Id = 41,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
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
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        byte[] before = await File.ReadAllBytesAsync(
            committedPath,
            TestContext.Current.CancellationToken
        );
        int reloadCalls = 0;
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .ReconcileCommittedUpscaledOutputAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                reloadProtectedOriginalsAsync: _ =>
                {
                    reloadCalls++;
                    return Task.FromResult(VersionedOriginalArchiveIndexTestHelper.Create(chapter));
                },
                heldLibraryBatch: held
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.AlreadySatisfied, result.Status);
        Assert.Equal(committedPath, result.FinalPath);
        Assert.Equal(0, reloadCalls);
        Assert.False(held.IsDisposed);
        Assert.False(index.IsStale);
        Assert.Null(index.GetMutationStaleReason());
        Assert.Equal(
            before,
            await File.ReadAllBytesAsync(committedPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WithHeldBatchNotCoveringRoots_RefusesWithoutMutation()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string otherRoot = Path.Combine(_tempDir, "other_library");
        Directory.CreateDirectory(otherRoot);
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(committedPath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        CreateCbz(
            Path.Combine(notUpscaledRoot, relativePath),
            ["001.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        var chapter = new Chapter
        {
            Id = 42,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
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
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        byte[] before = await File.ReadAllBytesAsync(
            committedPath,
            TestContext.Current.CancellationToken
        );
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [otherRoot],
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .ReconcileCommittedUpscaledOutputAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                heldLibraryBatch: held
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("does not cover", result.Reason ?? string.Empty);
        Assert.Equal(
            before,
            await File.ReadAllBytesAsync(committedPath, TestContext.Current.CancellationToken)
        );
        Assert.False(held.IsDisposed);
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(otherRoot));
        foreach (string root in roots)
        {
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WithHeldBatchAndStaleInitialSnapshot_RefusesWithoutMutation()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(committedPath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        CreateCbz(
            Path.Combine(notUpscaledRoot, relativePath),
            ["001.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        var chapter = new Chapter
        {
            Id = 43,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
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
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        index.Invalidate();
        byte[] before = await File.ReadAllBytesAsync(
            committedPath,
            TestContext.Current.CancellationToken
        );
        int reloadCalls = 0;
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .ReconcileCommittedUpscaledOutputAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                reloadProtectedOriginalsAsync: _ =>
                {
                    reloadCalls++;
                    return Task.FromResult(VersionedOriginalArchiveIndexTestHelper.Create(chapter));
                },
                heldLibraryBatch: held
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("cannot authorize reconciliation", result.Reason ?? string.Empty);
        Assert.Contains("stale", result.Reason ?? string.Empty);
        Assert.Equal(0, reloadCalls);
        Assert.Equal(
            before,
            await File.ReadAllBytesAsync(committedPath, TestContext.Current.CancellationToken)
        );
        Assert.False(held.IsDisposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WithHeldBatchReloadsStaleSnapshotOnceOnLaterAttempt()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        CreateCbz(committedPath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        CreateCbz(
            Path.Combine(notUpscaledRoot, relativePath),
            ["001.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        var chapter = new Chapter
        {
            Id = 44,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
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
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );
        int reloadContextCalls = 0;
        int reloadProtectedCalls = 0;

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .ReconcileCommittedUpscaledOutputAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ =>
                {
                    reloadContextCalls++;
                    if (reloadContextCalls == 2)
                    {
                        chapter.RelativePath = Path.Combine("Newer Series", "chapter.cbz");
                    }

                    return Task.CompletedTask;
                },
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                reloadProtectedOriginalsAsync: _ =>
                {
                    reloadProtectedCalls++;
                    return Task.FromResult(VersionedOriginalArchiveIndexTestHelper.Create(chapter));
                },
                heldLibraryBatch: held
            )
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        string finalPath = Path.Combine(upscaledRoot, "Newer Series", "chapter.cbz");
        Assert.Equal(finalPath, result.FinalPath);
        Assert.Equal(1, reloadProtectedCalls);
        Assert.False(File.Exists(committedPath));
        Assert.False(File.Exists(Path.Combine(upscaledRoot, relativePath)));
        Assert.True(File.Exists(finalPath));
        Assert.False(held.IsDisposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReconcileCommittedUpscaledOutput_WithHeldBatchStaleSnapshotAndNoReloader_ReturnsNeedsRecovery()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        string relativePath = Path.Combine("New Series", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, "Old Series", "chapter.cbz");
        CreateCbz(committedPath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        CreateCbz(
            Path.Combine(notUpscaledRoot, relativePath),
            ["001.jpg"],
            ComicInfoXml("New Series", "Chapter 1", "1")
        );
        var chapter = new Chapter
        {
            Id = 45,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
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
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );
        int reloadContextCalls = 0;

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .ReconcileCommittedUpscaledOutputAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ =>
                {
                    reloadContextCalls++;
                    if (reloadContextCalls == 2)
                    {
                        chapter.RelativePath = Path.Combine("Newer Series", "chapter.cbz");
                    }

                    return Task.CompletedTask;
                },
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                heldLibraryBatch: held
            )
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("became stale", result.Reason ?? string.Empty);
        Assert.False(File.Exists(committedPath));
        Assert.True(File.Exists(Path.Combine(upscaledRoot, relativePath)));
        Assert.False(File.Exists(Path.Combine(upscaledRoot, "Newer Series", "chapter.cbz")));
        Assert.False(held.IsDisposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithPreserveFlagAndHeldBatch_VerifiedDuplicateRemovalLeavesSnapshotCurrent()
    {
        var fileSystem = new GenericFileSystem();
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, _, string sourcePath, string targetPath, _) = CreateAdoptionScenario(
            "New Series"
        );
        CreateCbz(targetPath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.Copy(targetPath, sourcePath);
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                heldLibraryBatch: held,
                preserveProtectedOriginalsOnVerifiedSuccess: true
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.Equal(targetPath, result.FinalPath);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.False(index.IsStale);
        Assert.Null(index.GetMutationStaleReason());
        Assert.False(held.IsDisposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithPreserveFlag_DuplicateDeleteFailureInvalidatesSnapshot()
    {
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem
            .When(fs => fs.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(_ => throw new IOException("simulated duplicate quarantine move failure"));
        var metadataHandling = CreateRealMetadataHandling();
        (Chapter chapter, _, string sourcePath, string targetPath, _) = CreateAdoptionScenario(
            "New Series"
        );
        CreateCbz(targetPath, ["001.jpg"], ComicInfoXml("New Series", "Chapter 1", "1"));
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.Copy(targetPath, sourcePath);
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                heldLibraryBatch: held,
                preserveProtectedOriginalsOnVerifiedSuccess: true
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(index.IsStale);
        Assert.False(held.IsDisposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithPreserveFlag_DuplicateMetadataFailureInvalidatesSnapshot()
    {
        var fileSystem = new GenericFileSystem();
        (Chapter chapter, _, string sourcePath, string targetPath, _) = CreateAdoptionScenario(
            "New Series"
        );
        CreateCbz(targetPath, ["001.jpg"], ComicInfoXml("Old Series", "Chapter 1", "1"));
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.Copy(targetPath, sourcePath);
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(targetPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        _metadataHandling
            .WriteComicInfoAsync(targetPath, Arg.Any<ExtractedMetadata>())
            .Returns(Task.CompletedTask);
        _metadataHandling
            .ReadComicInfoAsync(targetPath)
            .Returns(
                Task.FromResult(
                    new ComicInfoReadResult(
                        true,
                        new ExtractedMetadata("Old Series", "Chapter 1", "1")
                    )
                )
            );
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                heldLibraryBatch: held,
                preserveProtectedOriginalsOnVerifiedSuccess: true
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(index.IsStale);
        Assert.False(held.IsDisposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithPreserveFlag_MetadataFailureAfterVerifiedMoveInvalidatesSnapshot()
    {
        var fileSystem = new GenericFileSystem();
        (Chapter chapter, _, string sourcePath, string targetPath, _) = CreateAdoptionScenario(
            "New Series"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        File.WriteAllText(sourcePath, "source-bytes");
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        _metadataHandling
            .WriteComicInfoAsync(sourcePath, Arg.Any<ExtractedMetadata>())
            .Returns(Task.CompletedTask);
        _metadataHandling
            .ReadComicInfoAsync(sourcePath)
            .Returns(
                Task.FromResult(
                    new ComicInfoReadResult(
                        true,
                        new ExtractedMetadata("Old Series", "Chapter 1", "1")
                    )
                )
            );
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                heldLibraryBatch: held,
                preserveProtectedOriginalsOnVerifiedSuccess: true
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("metadata failed", result.Reason ?? string.Empty);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(index.IsStale);
        Assert.False(held.IsDisposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveUpscaledFileWithReconciliation_WithPreserveFlag_PostMoveStateVerificationFailureInvalidatesSnapshot()
    {
        var fileSystem = new MoveThenDeleteTargetFileSystem();
        (Chapter chapter, _, string sourcePath, string targetPath, _) = CreateAdoptionScenario(
            "New Series"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        File.WriteAllText(sourcePath, "source-bytes");
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(sourcePath)
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", "Chapter 1", "1")));
        string[] roots = VersionedOriginalArchiveIndexTestHelper.RootsFor(chapter);
        OriginalArchiveIndex index = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        UpscaledFileReconciliationResult result = await UpscaledChapterFileHelper
            .MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
                _metadataHandling,
                _logger,
                chapter,
                sourcePath,
                targetPath,
                "New Series",
                TestContext.Current.CancellationToken,
                protectedOriginals: index,
                heldLibraryBatch: held,
                preserveProtectedOriginalsOnVerifiedSuccess: true
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("could not be verified", result.Reason ?? string.Empty);
        Assert.False(File.Exists(sourcePath));
        Assert.True(index.IsStale);
        Assert.False(held.IsDisposed);
    }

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

    private static byte[] LoadRealImageAsset(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestAssets", "RealImages", fileName);
        Assert.True(File.Exists(path), $"missing real encoder image asset '{path}'");
        return File.ReadAllBytes(path);
    }

    private static void CreateAssetCbz(
        string path,
        string pageName,
        byte[] pageBytes,
        string comicInfoXml,
        string? upscalerJson = null
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        void WriteEntry(string name, byte[] content)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            entryStream.Write(content);
        }

        WriteEntry(pageName, pageBytes);
        WriteEntry("ComicInfo.xml", Encoding.UTF8.GetBytes(comicInfoXml));
        if (upscalerJson is not null)
        {
            WriteEntry("upscaler.json", Encoding.UTF8.GetBytes(upscalerJson));
        }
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
            entryStream.Write(CreateValidPageBytes(page));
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

    private static byte[] CreateValidPageBytes(string pageName)
    {
        string extension = Path.GetExtension(pageName).ToLowerInvariant();
        byte variant = (byte)(pageName.Length % 251);
        return StructuralImageFixtures.Valid(extension, variant);
    }

    private (
        Chapter Chapter,
        string OriginalPath,
        string SourcePath,
        string TargetPath,
        string UpscaledRoot
    ) CreateAdoptionScenario(string expectedSeries, IReadOnlyList<string>? otherTitles = null)
    {
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        var manga = new Manga
        {
            PrimaryTitle = expectedSeries,
            OtherTitles = otherTitles
                ?.Select(title => new MangaAlternativeTitle { Title = title })
                .ToList()
                ?? [],
            Library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = notUpscaledRoot,
                UpscaledLibraryPath = upscaledRoot,
            },
        };
        var chapter = new Chapter
        {
            FileName = "chapter.cbz",
            RelativePath = Path.Combine(expectedSeries, "chapter.cbz"),
            Manga = manga,
        };
        return (
            chapter,
            chapter.NotUpscaledFullPath,
            Path.Combine(upscaledRoot, "Old Series", "chapter.cbz"),
            Path.Combine(upscaledRoot, ChapterArchivePath.Relative(expectedSeries, "chapter.cbz")),
            upscaledRoot
        );
    }

    private static bool TryCreateLink(Action create)
    {
        try
        {
            create();
            return true;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            return false;
        }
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
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains(fragment)),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private void AssertWarningLoggedContainingAll(params string[] fragments)
    {
        _logger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => fragments.All(fragment => o.ToString()!.Contains(fragment))),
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

    /// <summary>
    ///     Performs a real move but deletes the moved target when the source path is probed after
    ///     the move, so the boundary sees a verified move and the helper's own post-move state
    ///     check observes an unverified outcome.
    /// </summary>
    private sealed class MoveThenDeleteTargetFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();
        private string? _movedSource;
        private string? _movedTarget;

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            _inner.Move(sourceFileName, destFileName, overwrite);
            _movedSource = Path.GetFullPath(sourceFileName);
            _movedTarget = Path.GetFullPath(destFileName);
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path)
        {
            if (
                _movedSource is not null
                && _movedTarget is not null
                && string.Equals(Path.GetFullPath(path), _movedSource, StringComparison.Ordinal)
            )
            {
                if (File.Exists(_movedTarget))
                {
                    File.Delete(_movedTarget);
                }
            }

            return _inner.FileExists(path);
        }
    }
}
