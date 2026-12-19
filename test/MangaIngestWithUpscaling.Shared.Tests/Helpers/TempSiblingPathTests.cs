using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

public class TempSiblingPathTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ILogger _logger = Substitute.For<ILogger>();

    public TempSiblingPathTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "temp_sibling_test_" + Guid.NewGuid().ToString("N")[..8]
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
    public void For_KeepsTheReplacementBesideItsDestination()
    {
        string destination = Path.Combine(_tempRoot, "library", "chapter1.cbz");

        string temp = TempSiblingPath.For(destination, "splits");

        // Beside the destination on purpose: moving the replacement onto the chapter is then a rename,
        // which a reader of the chapter cannot observe half-done.
        Assert.Equal(Path.GetDirectoryName(destination), Path.GetDirectoryName(temp));
        Assert.StartsWith(
            $".{Path.GetFileNameWithoutExtension(destination)}.splits.",
            Path.GetFileName(temp)
        );
        Assert.EndsWith(".cbz.tmp", temp, StringComparison.Ordinal);
    }

    [Fact]
    public void For_BoundsAVeryLongDestinationName()
    {
        // A chapter filename can sit near the 255-byte limit; appending the label and a GUID to the
        // full name would push the temp path over it.
        string longName = new string('x', 240) + ".cbz";
        string destination = Path.Combine(_tempRoot, longName);

        string temp = TempSiblingPath.For(destination, "splits");

        Assert.True(
            Path.GetFileName(temp).Length < Path.GetFileName(destination).Length,
            "the temp name must be shorter than the destination name"
        );
        Assert.EndsWith(".tmp", temp, StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteStaleSiblings_WhenTheUpscalerLeftAStagingFile_ReclaimsItAndSparesTheChapter()
    {
        // The name comes from the engine rather than a literal: drift between the two rules is what
        // leaks the orphan, and only this sweep can reclaim one a hard kill left behind.
        string directory = Path.Combine(_tempRoot, "upscaled", "Series");
        Directory.CreateDirectory(directory);
        string chapter = Path.Combine(directory, "Chapter 5.cbz");
        string staging = OnnxUpscaleEngine.PartialPath(chapter);
        File.WriteAllText(chapter, "published");
        File.WriteAllText(staging, "half-written archive");
        // Both are aged past the retention, so the chapter survives on its name, not on its age.
        DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
        File.SetLastWriteTimeUtc(chapter, old);
        File.SetLastWriteTimeUtc(staging, old);

        TempSiblingPath.DeleteStaleSiblings(directory, _logger);

        Assert.False(File.Exists(staging));
        Assert.Equal("published", File.ReadAllText(chapter));
    }

    [Fact]
    public void DeleteStaleSiblings_ReclaimsOnlyOldTempReplacements()
    {
        string directory = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(directory);
        string stale = Path.Combine(directory, ".chapter1.cbz.splits.abcd.tmp");
        string inProgress = Path.Combine(directory, ".upscaled_7_abcd.tmp");
        string unrelatedTemp = Path.Combine(directory, "page.tmp");
        string chapter = Path.Combine(directory, "chapter1.cbz");
        File.WriteAllText(stale, "stale");
        File.WriteAllText(inProgress, "in progress");
        File.WriteAllText(unrelatedTemp, "unrelated");
        File.WriteAllText(chapter, "chapter");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(2));
        File.SetLastWriteTimeUtc(unrelatedTemp, DateTime.UtcNow - TimeSpan.FromDays(2));

        TempSiblingPath.DeleteStaleSiblings(directory, _logger);

        Assert.False(File.Exists(stale));
        // A replacement still being written — here or on another replica — keeps its temp.
        Assert.True(File.Exists(inProgress));
        // Only this codebase's dot-prefixed replacements are swept, never other temp-looking files.
        Assert.True(File.Exists(unrelatedTemp));
        Assert.True(File.Exists(chapter));
    }

    [Fact]
    public void DeleteStaleSiblings_NeverReclaimsSafetyTempAndProbeFiles()
    {
        string directory = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(directory);
        string deleteTemp = Path.Combine(directory, ".miwu-delete-0123456789abcdef.tmp");
        string probeTemp = Path.Combine(directory, ".miwu-root-alias-probe-0123456789abcdef.tmp");
        string replacement = Path.Combine(directory, ".chapter1.cbz.splits.abcd.tmp");
        File.WriteAllText(deleteTemp, "duplicate bytes awaiting recovery");
        File.WriteAllText(probeTemp, "root probe marker");
        File.WriteAllText(replacement, "stale replacement");
        DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
        File.SetLastWriteTimeUtc(deleteTemp, old);
        File.SetLastWriteTimeUtc(probeTemp, old);
        File.SetLastWriteTimeUtc(replacement, old);

        TempSiblingPath.DeleteStaleSiblings(directory, _logger);

        Assert.True(File.Exists(deleteTemp));
        Assert.True(File.Exists(probeTemp));
        Assert.False(File.Exists(replacement));
        Assert.False(TempSiblingPath.IsReplacementName(Path.GetFileName(deleteTemp)));
        Assert.False(TempSiblingPath.IsReplacementName(Path.GetFileName(probeTemp)));
    }

    [Fact]
    public void DeleteStaleSiblings_WithMissingDirectory_DoesNotThrow()
    {
        Exception? exception = Record.Exception(() =>
            TempSiblingPath.DeleteStaleSiblings(Path.Combine(_tempRoot, "missing"), _logger)
        );

        Assert.Null(exception);
    }
}
