using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Helpers;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

/// <summary>
/// Proves <see cref="UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync" /> marks the
/// held library mutation batch before creating a missing target directory, cleans that newly
/// created directory on refusal/failure, and preserves a pre-existing directory.
/// </summary>
public class UpscaledChapterFileHelperDirectoryGateTests : IDisposable
{
    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly string _tempDir;

    public UpscaledChapterFileHelperDirectoryGateTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("upscaled-helper-directory-gate-").FullName;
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
    public async Task NewlyCreatedTargetDirectory_OnRefusalAfterCreation_CleansDirectoryAndVersionWasMarkedBeforeCreation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Chapter chapter,
            string notRoot,
            string upscaledRoot,
            string sourcePath,
            string targetPath
        ) = await CreateFixtureAsync("created-refusal", createTargetDirectory: false);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Assert.False(Directory.Exists(targetDirectory));
        long upscaledBefore = LibraryArchiveMutationGate.GetMutationVersion([upscaledRoot]);
        long notUpscaledBefore = LibraryArchiveMutationGate.GetMutationVersion([notRoot]);
        var fileSystem = new HookedFileSystem
        {
            // A completed external mutation epoch right after directory creation makes the
            // boundary refuse the move before it marks the batch itself. The only way the final
            // version can include the held batch's publication is a mark before CreateDirectory.
            OnCreateDirectory = _ =>
                LibraryArchiveMutationGate.MarkLibraryMutated([notRoot, upscaledRoot]),
        };
        IMetadataHandlingService metadata = CreateAlreadyCorrectMetadata();

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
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
        Assert.False(Directory.Exists(targetDirectory));
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(
            upscaledBefore + 2,
            LibraryArchiveMutationGate.GetMutationVersion([upscaledRoot])
        );
        Assert.Equal(
            notUpscaledBefore + 2,
            LibraryArchiveMutationGate.GetMutationVersion([notRoot])
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PreexistingTargetDirectory_WhenMoveFails_IsPreservedAndVersionStillAdvances()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Chapter chapter,
            string notRoot,
            string upscaledRoot,
            string sourcePath,
            string targetPath
        ) = await CreateFixtureAsync("preexisting-failure", createTargetDirectory: true);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        Assert.True(Directory.Exists(targetDirectory));
        long upscaledBefore = LibraryArchiveMutationGate.GetMutationVersion([upscaledRoot]);
        var fileSystem = new HookedFileSystem
        {
            OnMove = (_, _, _) => throw new IOException("injected move failure"),
        };
        IMetadataHandlingService metadata = CreateAlreadyCorrectMetadata();

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                fileSystem,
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
        Assert.True(Directory.Exists(targetDirectory));
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(
            upscaledBefore + 1,
            LibraryArchiveMutationGate.GetMutationVersion([upscaledRoot])
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Assert.False(ChapterArchiveWriteGate.IsTracked(targetPath));
    }

    private async Task<(
        Chapter Chapter,
        string NotRoot,
        string UpscaledRoot,
        string SourcePath,
        string TargetPath
    )> CreateFixtureAsync(string name, bool createTargetDirectory)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Path.Combine(_tempDir, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, name, "upscaled");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relative = Path.Combine("Series", "chapter.cbz");
        var chapter = new Chapter
        {
            Id = 501,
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
        if (createTargetDirectory)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        }

        return (chapter, notRoot, upscaledRoot, sourcePath, targetPath);
    }

    private static IMetadataHandlingService CreateAlreadyCorrectMetadata()
    {
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", "Chapter 1", "1")));
        return metadata;
    }

    private sealed class HookedFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public Action<string>? OnCreateDirectory { get; init; }

        public Action<string, string, bool>? OnMove { get; init; }

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            OnMove?.Invoke(sourceFileName, destFileName, overwrite);
            _inner.Move(sourceFileName, destFileName, overwrite);
        }

        public void CreateDirectory(string path)
        {
            _inner.CreateDirectory(path);
            OnCreateDirectory?.Invoke(path);
        }

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);
    }
}
