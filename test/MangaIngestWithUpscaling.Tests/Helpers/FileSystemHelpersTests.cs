using MangaIngestWithUpscaling.Helpers;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class FileSystemHelpersTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ILogger _logger = Substitute.For<ILogger>();

    public FileSystemHelpersTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "fs_helpers_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    public void DeleteEmptySubfolders_WithMissingDirectory_DoesNotThrow()
    {
        string missing = Path.Combine(_tempRoot, "missing");

        Exception? exception = Record.Exception(() =>
            FileSystemHelpers.DeleteEmptySubfolders(missing, _logger)
        );

        Assert.Null(exception);
    }

    [Fact]
    public void DeleteEmptySubfolders_RemovesEmptyFoldersAndKeepsNonEmptyOnes()
    {
        string emptyNested = Path.Combine(_tempRoot, "a", "b");
        Directory.CreateDirectory(emptyNested);

        string keep = Path.Combine(_tempRoot, "keep");
        Directory.CreateDirectory(keep);
        File.WriteAllText(Path.Combine(keep, "file.txt"), "content");

        FileSystemHelpers.DeleteEmptySubfolders(_tempRoot, _logger);

        Assert.False(Directory.Exists(emptyNested));
        Assert.True(Directory.Exists(keep));
    }

    [Fact]
    public void DeleteIfEmpty_DeletesAnEmptyDirectory()
    {
        string empty = Path.Combine(_tempRoot, "empty");
        Directory.CreateDirectory(empty);

        bool deleted = FileSystemHelpers.DeleteIfEmpty(empty, _logger);

        Assert.True(deleted);
        Assert.False(Directory.Exists(empty));
    }

    [Fact]
    public void DeleteIfEmpty_PreservesADirectoryContainingSafetyArtifacts()
    {
        string quarantine = Path.Combine(_tempRoot, "quarantine");
        Directory.CreateDirectory(quarantine);
        string deleteTemp = Path.Combine(quarantine, ".miwu-delete-0123456789abcdef.tmp");
        File.WriteAllText(deleteTemp, "duplicate chapter bytes awaiting recovery");
        string staged = Path.Combine(_tempRoot, "staged");
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(staged, ".miwu-staged-0123456789abcdef.cbz"), "staged");

        Assert.False(FileSystemHelpers.DeleteIfEmpty(quarantine, _logger));
        Assert.False(FileSystemHelpers.DeleteIfEmpty(staged, _logger));
        Assert.True(File.Exists(deleteTemp));
        Assert.True(Directory.Exists(staged));
    }
}
