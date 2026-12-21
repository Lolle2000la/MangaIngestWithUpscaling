using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

public sealed class SourceArchiveFingerprintTests : IDisposable
{
    private readonly string _tempRoot;

    public SourceArchiveFingerprintTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("source-fingerprint-test-").FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void TryCapture_WhenPathIsMissingOrEmpty_ReturnsFalseWithoutThrowing()
    {
        Assert.False(
            SourceArchiveFingerprint.TryCapture(null, out SourceArchiveFingerprint? nullFingerprint)
        );
        Assert.Null(nullFingerprint);
        Assert.False(
            SourceArchiveFingerprint.TryCapture(
                string.Empty,
                out SourceArchiveFingerprint? emptyFingerprint
            )
        );
        Assert.Null(emptyFingerprint);
        Assert.False(
            SourceArchiveFingerprint.TryCapture(
                "   ",
                out SourceArchiveFingerprint? whitespaceFingerprint
            )
        );
        Assert.Null(whitespaceFingerprint);

        string missingPath = Path.Combine(_tempRoot, "missing-archive.cbz");
        Assert.False(
            SourceArchiveFingerprint.TryCapture(
                missingPath,
                out SourceArchiveFingerprint? missingFingerprint
            )
        );
        Assert.Null(missingFingerprint);
    }

    [Fact]
    public void TryCapture_IdenticalFile_FingerprintsMatch()
    {
        string path = Path.Combine(_tempRoot, "source.cbz");
        File.WriteAllBytes(path, BuildSampleArchiveBytes());

        Assert.True(SourceArchiveFingerprint.TryCapture(path, out SourceArchiveFingerprint? first));
        Assert.True(
            SourceArchiveFingerprint.TryCapture(path, out SourceArchiveFingerprint? second)
        );

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(BuildSampleArchiveBytes().Length, first!.Length);
        Assert.True(first.Matches(second));
        Assert.False(first.Matches(null));
    }

    [Fact]
    public void Matches_WhenLengthChanges_DoesNotMatch()
    {
        string path = Path.Combine(_tempRoot, "source-length.cbz");
        byte[] original = BuildSampleArchiveBytes();
        File.WriteAllBytes(path, original);
        Assert.True(SourceArchiveFingerprint.TryCapture(path, out SourceArchiveFingerprint? first));

        // Same file, one extra byte: the length alone must break the match.
        byte[] grown = new byte[original.Length + 1];
        original.CopyTo(grown, 0);
        File.WriteAllBytes(path, grown);
        Assert.True(
            SourceArchiveFingerprint.TryCapture(path, out SourceArchiveFingerprint? second)
        );

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(original.Length, first!.Length);
        Assert.Equal(grown.Length, second!.Length);
        Assert.False(first.Matches(second));
    }

    [Fact]
    public void Matches_WhenTailChangesWithSameLengthAndTimestamps_SampleHashDiffersAndDoesNotMatch()
    {
        string path = Path.Combine(_tempRoot, "source-tail.cbz");
        // Comfortably beyond the 8 KiB sampled head+tail so the mutated byte lands in the tail
        // sample region only.
        byte[] original = BuildSampleArchiveBytes();
        Assert.True(original.Length > 12 * 1024);
        File.WriteAllBytes(path, original);
        Assert.True(SourceArchiveFingerprint.TryCapture(path, out SourceArchiveFingerprint? first));
        Assert.NotNull(first);

        // Same length, only a tail byte changes. The in-place overwrite keeps the inode, so the
        // creation time is preserved on filesystems that track birth time; the last-write time is
        // restored explicitly so only the content sample can distinguish the two captures.
        byte[] rewritten = new byte[original.Length];
        original.CopyTo(rewritten, 0);
        rewritten[rewritten.Length - 100] ^= 0xFF;
        File.WriteAllBytes(path, rewritten);
        File.SetLastWriteTimeUtc(path, first!.LastWriteTimeUtc);

        Assert.True(
            SourceArchiveFingerprint.TryCapture(path, out SourceArchiveFingerprint? second)
        );
        Assert.NotNull(second);
        Assert.Equal(first.Length, second!.Length);
        Assert.Equal(first.LastWriteTimeUtc, second.LastWriteTimeUtc);
        Assert.Equal(first.CreationTimeUtc, second.CreationTimeUtc);
        Assert.NotEqual(first.ContentSampleHash, second.ContentSampleHash);
        Assert.False(first.Matches(second));
    }

    /// <summary>
    ///     Deterministic pseudo-random bytes larger than the fingerprint's head+tail sample so the
    ///     tail region is exercised. Content is fixed-seed, so the test is reproducible.
    /// </summary>
    private static byte[] BuildSampleArchiveBytes()
    {
        byte[] bytes = new byte[16 * 1024];
        Random random = new(20261221);
        random.NextBytes(bytes);
        return bytes;
    }
}
