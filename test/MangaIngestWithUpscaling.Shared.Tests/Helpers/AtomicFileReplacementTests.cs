using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

public class AtomicFileReplacementTests : IDisposable
{
    private readonly string _tempRoot;

    public AtomicFileReplacementTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "atomic_replacement_test_" + Guid.NewGuid().ToString("N")[..8]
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
    public void CommitExclusive_WhenDestinationExists_RefusesAndPreservesExistingBytes()
    {
        string destination = Path.Combine(_tempRoot, "chapter.cbz");
        File.WriteAllText(destination, "existing chapter");
        AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
            destination,
            "test",
            NullLogger.Instance
        );
        string tempPath = replacement.TempPath;
        File.WriteAllText(tempPath, "replacement bytes");

        try
        {
            Assert.Throws<IOException>(() => replacement.CommitExclusive());

            // The existing chapter must survive byte-for-byte and the uncommitted temp must remain
            // so Dispose can clean it up.
            Assert.Equal("existing chapter", File.ReadAllText(destination));
            Assert.True(File.Exists(tempPath));
            Assert.Equal("replacement bytes", File.ReadAllText(tempPath));
        }
        finally
        {
            replacement.Dispose();
        }

        Assert.Equal("existing chapter", File.ReadAllText(destination));
        Assert.False(File.Exists(tempPath));
    }

    [Fact]
    public void CommitExclusive_WhenDestinationIsMissing_PublishesAndDisposeKeepsIt()
    {
        string destination = Path.Combine(_tempRoot, "fresh.cbz");
        AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
            destination,
            "test",
            NullLogger.Instance
        );
        string tempPath = replacement.TempPath;
        File.WriteAllText(tempPath, "fresh bytes");

        replacement.CommitExclusive();
        replacement.Dispose();

        Assert.True(File.Exists(destination));
        Assert.Equal("fresh bytes", File.ReadAllText(destination));
        Assert.False(File.Exists(tempPath));
    }

    [Fact]
    public void CommitExclusive_WithFileSystem_RefusesExistingDestinationWithoutOverwrite()
    {
        string destination = Path.Combine(_tempRoot, "chapter_fs.cbz");
        File.WriteAllText(destination, "existing chapter");
        var fileSystem = new RecordingFileSystem();
        AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
            destination,
            "test",
            NullLogger.Instance
        );
        string tempPath = replacement.TempPath;
        File.WriteAllText(tempPath, "replacement bytes");

        try
        {
            Assert.Throws<IOException>(() => replacement.CommitExclusive(fileSystem));

            RecordingFileSystem.MoveCall move = Assert.Single(fileSystem.Moves);
            Assert.False(move.Overwrite);
            Assert.Equal(destination, move.Destination);
            Assert.Equal("existing chapter", File.ReadAllText(destination));
            Assert.True(File.Exists(tempPath));
        }
        finally
        {
            replacement.Dispose();
        }

        Assert.Equal("existing chapter", File.ReadAllText(destination));
        Assert.False(File.Exists(tempPath));
    }
}
