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
    public void DeleteStaleSiblings_ReclaimsStaleProbeAndKeepsFreshProbe()
    {
        string directory = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(directory);
        string staleProbe = Path.Combine(directory, ".miwu-root-alias-probe-0123456789abcdef.tmp");
        string freshProbe = Path.Combine(directory, ".miwu-root-alias-probe-fedcba9876543210.tmp");
        string replacement = Path.Combine(directory, ".chapter1.cbz.splits.abcd.tmp");
        File.WriteAllText(staleProbe, "stale root probe marker");
        File.WriteAllText(freshProbe, "fresh root probe marker");
        File.WriteAllText(replacement, "stale replacement");
        DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
        File.SetLastWriteTimeUtc(staleProbe, old);
        File.SetLastWriteTimeUtc(replacement, old);

        TempSiblingPath.DeleteStaleSiblings(directory, _logger);

        // Root probe markers hold no chapter bytes, so a stale one is reclaimed; an in-progress
        // probe is left alone.
        Assert.False(File.Exists(staleProbe));
        Assert.True(File.Exists(freshProbe));
        Assert.False(File.Exists(replacement));
        Assert.False(TempSiblingPath.IsReplacementName(Path.GetFileName(staleProbe)));
        Assert.False(TempSiblingPath.IsReplacementName(Path.GetFileName(freshProbe)));
        Assert.True(TempSiblingPath.IsRootAliasProbeName(Path.GetFileName(staleProbe)));
    }

    [Fact]
    public void DeleteStaleSiblings_NeverReclaimsDeleteQuarantineAndLogsAWarning()
    {
        string directory = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(directory);
        string deleteTemp = Path.Combine(directory, ".miwu-delete-0123456789abcdef.tmp");
        File.WriteAllText(deleteTemp, "duplicate bytes awaiting recovery");
        File.SetLastWriteTimeUtc(deleteTemp, DateTime.UtcNow - TimeSpan.FromDays(2));
        var logger = new CapturingLogger();

        TempSiblingPath.DeleteStaleSiblings(directory, logger);

        Assert.True(File.Exists(deleteTemp));
        Assert.True(TempSiblingPath.IsSafetyQuarantineName(Path.GetFileName(deleteTemp)));
        Assert.False(TempSiblingPath.IsReplacementName(Path.GetFileName(deleteTemp)));
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains(deleteTemp, StringComparison.Ordinal)
        );
    }

    [Fact]
    public void DeleteStaleSiblings_NeverReclaimsStagedOrBackupArtifacts()
    {
        string directory = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, ".miwu-staged-0123456789abcdef.cbz");
        string backup = Path.Combine(directory, ".miwu-backup-0123456789abcdef.cbz");
        File.WriteAllText(staged, "staged publish bytes");
        File.WriteAllText(backup, "backup chapter bytes");
        File.SetLastWriteTimeUtc(staged, DateTime.UtcNow - TimeSpan.FromDays(2));
        File.SetLastWriteTimeUtc(backup, DateTime.UtcNow - TimeSpan.FromDays(2));
        var logger = new CapturingLogger();

        TempSiblingPath.DeleteStaleSiblings(directory, logger);

        Assert.True(File.Exists(staged));
        Assert.True(File.Exists(backup));
        Assert.True(TempSiblingPath.IsStagedSafetyName(Path.GetFileName(staged)));
        Assert.True(TempSiblingPath.IsBackupSafetyName(Path.GetFileName(backup)));
        Assert.False(TempSiblingPath.IsReplacementName(Path.GetFileName(staged)));
        Assert.False(TempSiblingPath.IsReplacementName(Path.GetFileName(backup)));
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains(staged, StringComparison.Ordinal)
        );
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains(backup, StringComparison.Ordinal)
        );
    }

    [Fact]
    public void SweepStaleRootAliasProbes_ReclaimsOnlyStaleProbesAndSurfacesPreservedArtifacts()
    {
        string directory = Path.Combine(_tempRoot, "root");
        Directory.CreateDirectory(directory);
        string staleProbe = Path.Combine(directory, ".miwu-root-alias-probe-0123456789abcdef.tmp");
        string freshProbe = Path.Combine(directory, ".miwu-root-alias-probe-fedcba9876543210.tmp");
        string deleteTemp = Path.Combine(directory, ".miwu-delete-0123456789abcdef.tmp");
        string staged = Path.Combine(directory, ".miwu-staged-0123456789abcdef.cbz");
        string backup = Path.Combine(directory, ".miwu-backup-0123456789abcdef.cbz");
        string replacement = Path.Combine(directory, ".chapter.cbz.splits.abcd.tmp");
        string chapter = Path.Combine(directory, "chapter.cbz");
        File.WriteAllText(staleProbe, "stale root probe marker");
        File.WriteAllText(freshProbe, "fresh root probe marker");
        File.WriteAllText(deleteTemp, "quarantined bytes");
        File.WriteAllText(staged, "staged bytes");
        File.WriteAllText(backup, "backup bytes");
        File.WriteAllText(replacement, "stale replacement");
        File.WriteAllText(chapter, "chapter");
        DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
        foreach (
            string aged in new[] { staleProbe, deleteTemp, staged, backup, replacement, chapter }
        )
        {
            File.SetLastWriteTimeUtc(aged, old);
        }

        var logger = new CapturingLogger();
        TempSiblingPath.SweepStaleRootAliasProbes(directory, logger);

        Assert.False(File.Exists(staleProbe));
        Assert.True(File.Exists(freshProbe));
        Assert.Equal("fresh root probe marker", File.ReadAllText(freshProbe));
        Assert.Equal("quarantined bytes", File.ReadAllText(deleteTemp));
        Assert.Equal("staged bytes", File.ReadAllText(staged));
        Assert.Equal("backup bytes", File.ReadAllText(backup));
        Assert.Equal("stale replacement", File.ReadAllText(replacement));
        Assert.Equal("chapter", File.ReadAllText(chapter));
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information
            && e.Message.Contains(staleProbe, StringComparison.Ordinal)
        );
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains(deleteTemp, StringComparison.Ordinal)
        );
    }

    [Fact]
    public void SweepStaleRootAliasProbes_WithMissingDirectory_DoesNotThrow()
    {
        Exception? exception = Record.Exception(() =>
            TempSiblingPath.SweepStaleRootAliasProbes(
                Path.Combine(_tempRoot, "missing-root"),
                _logger
            )
        );

        Assert.Null(exception);
    }

    [Fact]
    public void ContainsSafetyArtifact_IsTrueForAnyMiwuEntryOnly()
    {
        string withArtifact = Path.Combine(_tempRoot, "with_artifact");
        string withoutArtifact = Path.Combine(_tempRoot, "without_artifact");
        Directory.CreateDirectory(withArtifact);
        Directory.CreateDirectory(withoutArtifact);
        File.WriteAllText(
            Path.Combine(withArtifact, ".miwu-backup-0123456789abcdef.cbz"),
            "backup"
        );
        File.WriteAllText(Path.Combine(withoutArtifact, "chapter.cbz"), "chapter");
        File.WriteAllText(Path.Combine(withoutArtifact, ".chapter.cbz.tmp"), "replacement");

        Assert.True(TempSiblingPath.ContainsSafetyArtifact(withArtifact));
        Assert.False(TempSiblingPath.ContainsSafetyArtifact(withoutArtifact));
    }

    [Theory]
    [InlineData("Chapter 5.part-39118daa238c46e1a56fd368d89d1a76.cbz")]
    [InlineData("Series 1.dots in stem.part-39118daa238c46e1a56fd368d89d1a76.cbz")]
    [InlineData("Chapter 5.part-39118DAA238C46E1A56FD368D89D1A76.cbz")]
    [InlineData(".part-39118daa238c46e1a56fd368d89d1a76.cbz")]
    [InlineData("Page.part-39118daa238c46e1a56fd368d89d1a76.png")]
    public void IsLegacyPartialName_MatchesLegacyStagingShape(string name)
    {
        Assert.True(TempSiblingPath.IsLegacyPartialName(name));
    }

    [Theory]
    [InlineData("Chapter 5.part-39118daa238c46e1a56fd368d89d1a76.cbz.tmp")]
    [InlineData(".part-39118daa238c46e1a56fd368d89d1a76.cbz.tmp")]
    [InlineData("Chapter.part-123.cbz")]
    [InlineData("Chapter.part-39118daa238c46e1a56fd368d89d1a7.cbz")]
    [InlineData("Chapter.part-39118daa238c46e1a56fd368d89d1a766.cbz")]
    [InlineData("Chapter.part-39118daa238c46e1a56fd368d89d1a7g.cbz")]
    [InlineData("Chapter.part-39118daa238c46e1a56fd368d89d1a76")]
    [InlineData("Chapter.part-39118daa238c46e1a56fd368d89d1a76.")]
    [InlineData("Chapter.part-39118daa238c46e1a56fd368d89d1a76.tar.gz")]
    [InlineData("Chapter 5.cbz")]
    [InlineData(".miwu-backup-0123456789abcdef.cbz")]
    public void IsLegacyPartialName_RejectsNonLegacyNames(string name)
    {
        Assert.False(TempSiblingPath.IsLegacyPartialName(name));
    }

    [Theory]
    [InlineData("Chapter 5.part-39118daa238c46e1a56fd368d89d1a76.cbz", "Chapter 5.cbz")]
    [InlineData("Chapter 5.part-39118DAA238C46E1A56FD368D89D1A76.CBZ", "Chapter 5.cbz")]
    [InlineData(
        "Series 1.dots in stem.part-39118daa238c46e1a56fd368d89d1a76.cbz",
        "Series 1.dots in stem.cbz"
    )]
    public void TryGetLegacyPartialCanonicalSiblingName_DerivesCanonicalChapterSibling(
        string name,
        string expected
    )
    {
        Assert.True(
            TempSiblingPath.TryGetLegacyPartialCanonicalSiblingName(name, out string canonical)
        );
        Assert.Equal(expected, canonical);
    }

    [Theory]
    [InlineData(".part-39118daa238c46e1a56fd368d89d1a76.cbz")]
    [InlineData("Page.part-39118daa238c46e1a56fd368d89d1a76.png")]
    [InlineData("Chapter 5.part-39118daa238c46e1a56fd368d89d1a76.cbz.tmp")]
    [InlineData("Chapter.part-123.cbz")]
    [InlineData("Chapter 5.cbz")]
    [InlineData(".miwu-backup-0123456789abcdef.cbz")]
    public void TryGetLegacyPartialCanonicalSiblingName_RejectsNonChapterLegacyNames(string name)
    {
        Assert.False(
            TempSiblingPath.TryGetLegacyPartialCanonicalSiblingName(name, out string canonical)
        );
        Assert.Equal(string.Empty, canonical);
    }

    [Fact]
    public void IsLegacyPartialName_DoesNotMatchCurrentStagingPath()
    {
        string current = Path.GetFileName(
            OnnxUpscaleEngine.PartialPath(Path.Combine(_tempRoot, "Chapter 5.cbz"))
        );

        Assert.False(TempSiblingPath.IsLegacyPartialName(current));
        Assert.True(TempSiblingPath.IsReplacementName(current));
    }

    [Fact]
    public void DeleteStaleSiblings_NeverDeletesLegacyPartialStagingFile()
    {
        string directory = Path.Combine(_tempRoot, "upscaled", "Series");
        Directory.CreateDirectory(directory);
        string legacy = Path.Combine(
            directory,
            "Chapter 5.part-39118daa238c46e1a56fd368d89d1a76.cbz"
        );
        byte[] bytes = [0x50, 0x4B, 0x03, 0x04];
        File.WriteAllBytes(legacy, bytes);
        File.SetLastWriteTimeUtc(legacy, DateTime.UtcNow - TimeSpan.FromDays(2));

        TempSiblingPath.DeleteStaleSiblings(directory, _logger);

        Assert.True(File.Exists(legacy));
        Assert.Equal(bytes, File.ReadAllBytes(legacy));
        Assert.False(TempSiblingPath.IsReplacementName(Path.GetFileName(legacy)));
    }

    [Fact]
    public void SweepStaleRootAliasProbes_PreservesAgedLegacyPartialStagingFile()
    {
        string directory = Path.Combine(_tempRoot, "root");
        Directory.CreateDirectory(directory);
        string legacy = Path.Combine(
            directory,
            "Chapter 5.part-39118daa238c46e1a56fd368d89d1a76.cbz"
        );
        byte[] bytes = [0x50, 0x4B, 0x03, 0x04];
        File.WriteAllBytes(legacy, bytes);
        File.SetLastWriteTimeUtc(legacy, DateTime.UtcNow - TimeSpan.FromDays(2));

        TempSiblingPath.SweepStaleRootAliasProbes(directory, _logger);

        Assert.True(File.Exists(legacy));
        Assert.Equal(bytes, File.ReadAllBytes(legacy));
    }

    [Fact]
    public void ContainsSafetyArtifact_IsTrueForLegacyPartialStagingFile()
    {
        string directory = Path.Combine(_tempRoot, "with_legacy_partial");
        Directory.CreateDirectory(directory);
        string legacy = Path.Combine(
            directory,
            "Chapter 5.part-39118daa238c46e1a56fd368d89d1a76.cbz"
        );
        File.WriteAllBytes(legacy, [0x50, 0x4B, 0x03, 0x04]);

        Assert.True(TempSiblingPath.ContainsSafetyArtifact(directory));
        Assert.True(File.Exists(legacy));
    }

    [Theory]
    [InlineData(".miwu-upscale-0123456789abcdef0123456789abcdef.cbz", true)]
    [InlineData(".miwu-upscale-0123456789abcdef0123456789abcdef.source.cbz", true)]
    [InlineData(".miwu-staged-0123456789abcdef0123456789abcdef.cbz", false)]
    [InlineData(".miwu-backup-0123456789abcdef0123456789abcdef.cbz", false)]
    [InlineData("chapter.cbz", false)]
    [InlineData(".miwu-upscale", false)]
    public void IsUpscaleRunArtifactName_MatchesOnlyRunOwnedPrefix(string name, bool expected)
    {
        Assert.Equal(expected, TempSiblingPath.IsUpscaleRunArtifactName(name));
    }

    [Fact]
    public void DeleteStaleSiblings_PreservesUpscaleRunArtifactsWithoutWarning()
    {
        string directory = Path.Combine(_tempRoot, "upscaled_root");
        Directory.CreateDirectory(directory);
        string staging = Path.Combine(
            directory,
            ".miwu-upscale-0123456789abcdef0123456789abcdef.cbz"
        );
        string snapshot = Path.Combine(
            directory,
            ".miwu-upscale-0123456789abcdef0123456789abcdef.source.cbz"
        );
        File.WriteAllText(staging, "staging");
        File.WriteAllText(snapshot, "snapshot");
        DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
        File.SetLastWriteTimeUtc(staging, old);
        File.SetLastWriteTimeUtc(snapshot, old);
        var logger = new CapturingLogger();

        TempSiblingPath.DeleteStaleSiblings(directory, logger);

        // They are private run-owned transient artifacts, never swept and never surfaced as
        // preserved safety artifacts (an upscale may be active without holding the library gate).
        Assert.True(File.Exists(staging));
        Assert.True(File.Exists(snapshot));
        Assert.Equal("staging", File.ReadAllText(staging));
        Assert.Equal("snapshot", File.ReadAllText(snapshot));
        Assert.DoesNotContain(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && (
                e.Message.Contains(staging, StringComparison.Ordinal)
                || e.Message.Contains(snapshot, StringComparison.Ordinal)
            )
        );
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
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
