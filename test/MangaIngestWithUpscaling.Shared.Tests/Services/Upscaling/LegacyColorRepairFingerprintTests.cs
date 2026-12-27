using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
///     The (source, upscaled) pair fingerprint: stable for an unchanged pair, changed by any
///     length or write-time change on either side, and null — never an exception — when an
///     archive is missing.
/// </summary>
public class LegacyColorRepairFingerprintTests : IDisposable
{
    private readonly string _tempDir;

    public LegacyColorRepairFingerprintTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("legacy_repair_fingerprint").FullName;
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
    public void Compute_WhenEitherArchiveIsMissing_ReturnsNull()
    {
        string source = CreateFile("source.cbz", 64);

        Assert.Null(
            LegacyColorRepairFingerprint.Compute(source, Path.Combine(_tempDir, "gone.cbz"))
        );
        Assert.Null(
            LegacyColorRepairFingerprint.Compute(Path.Combine(_tempDir, "gone.cbz"), source)
        );
        Assert.Null(
            LegacyColorRepairFingerprint.Compute(
                Path.Combine(_tempDir, "gone1.cbz"),
                Path.Combine(_tempDir, "gone2.cbz")
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_WhenBothArchivesExist_ReturnsLowercaseHexSha256()
    {
        string source = CreateFile("source.cbz", 64);
        string output = CreateFile("output.cbz", 128);

        string? fingerprint = LegacyColorRepairFingerprint.Compute(source, output);

        Assert.NotNull(fingerprint);
        Assert.Equal(64, fingerprint!.Length);
        Assert.Matches("^[0-9a-f]{64}$", fingerprint);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_IsDeterministic_ForTheSamePair()
    {
        string source = CreateFile("source.cbz", 64);
        string output = CreateFile("output.cbz", 128);

        Assert.Equal(
            LegacyColorRepairFingerprint.Compute(source, output),
            LegacyColorRepairFingerprint.Compute(source, output)
        );
        Assert.Equal(
            LegacyColorRepairFingerprint.Compute(source, output),
            LegacyColorRepairFingerprint.ComputeForPaths(source, output)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_ChangingEitherLength_ChangesTheFingerprint()
    {
        string source = CreateFile("source.cbz", 64);
        string output = CreateFile("output.cbz", 128);
        string before = LegacyColorRepairFingerprint.Compute(source, output)!;
        DateTime originalWriteTime = File.GetLastWriteTimeUtc(output);

        File.WriteAllBytes(output, new byte[64]);

        Assert.NotEqual(before, LegacyColorRepairFingerprint.Compute(source, output));

        // And back again, restoring the write time as well: the fingerprint tracks the current
        // file state, not a memory of it.
        File.WriteAllBytes(output, new byte[128]);
        File.SetLastWriteTimeUtc(output, originalWriteTime);
        Assert.Equal(before, LegacyColorRepairFingerprint.Compute(source, output));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_ChangingEitherWriteTime_ChangesTheFingerprint()
    {
        string source = CreateFile("source.cbz", 64);
        string output = CreateFile("output.cbz", 128);
        string before = LegacyColorRepairFingerprint.Compute(source, output)!;

        // Same length, later write time: a re-upscale that happens to write the same size.
        File.SetLastWriteTimeUtc(output, DateTime.UtcNow.AddMinutes(5));

        Assert.NotEqual(before, LegacyColorRepairFingerprint.Compute(source, output));

        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(5));
        Assert.NotEqual(before, LegacyColorRepairFingerprint.Compute(source, output));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_DifferentPaths_FingerprintDifferently()
    {
        string source = CreateFile("source.cbz", 64);
        string output = CreateFile("output.cbz", 128);
        string outputCopy = CreateFile("output-copy.cbz", 128);
        File.WriteAllBytes(outputCopy, File.ReadAllBytes(output));

        Assert.NotEqual(
            LegacyColorRepairFingerprint.Compute(source, output),
            LegacyColorRepairFingerprint.Compute(source, outputCopy)
        );
    }

    private string CreateFile(string name, long length)
    {
        string path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, new byte[length]);
        return path;
    }
}
